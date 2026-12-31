#Requires -Version 7.4
param(
    [Parameter(Mandatory)][string]$Rid,
    [Parameter(Mandatory)][string]$NativeDir
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
Set-Location (Join-Path $PSScriptRoot '..')

function Get-CanonicalPath([string]$Path) {
    if (!$IsWindows) {
        return realpath $Path
    }

    $item = Get-Item -LiteralPath $Path
    if (![IO.Path]::GetDirectoryName($item.FullName)) { return $item.FullName }
    $target = $item.ResolveLinkTarget($true)
    if ($target) { $item = $target }
    $parent = Split-Path -Path $item.FullName -Parent
    if (!$parent) { return $item.FullName }
    Join-Path (Get-CanonicalPath $parent) $item.Name
}

function Invoke-SmokeCli([string]$Step, [string[]]$CommandArgs) {
    $startInfo = [Diagnostics.ProcessStartInfo]::new($cli)
    foreach ($arg in @('--output', 'json') + $CommandArgs) {
        $startInfo.ArgumentList.Add($arg)
    }
    $startInfo.UseShellExecute = $false
    $startInfo.RedirectStandardOutput = $true
    $startInfo.RedirectStandardError = $true
    foreach ($entry in $smokeEnvironment.GetEnumerator()) {
        if ($null -eq $entry.Value) { [void]$startInfo.Environment.Remove($entry.Key) }
        else { $startInfo.Environment[$entry.Key] = $entry.Value }
    }
    $process = [Diagnostics.Process]::Start($startInfo)
    try {
        $output = $process.StandardOutput.ReadToEndAsync()
        $errors = $process.StandardError.ReadToEndAsync()
        if (!$process.WaitForExit(60000) -or ![Threading.Tasks.Task]::WaitAll(@($output, $errors), 5000)) {
            if (!$process.HasExited) { $process.Kill() }
            throw "Timed out waiting for $Step or its captured output"
        }
        $stdout = Join-Path $results "smoke-$Step.stdout.log"
        $stderr = Join-Path $results "smoke-$Step.stderr.log"
        Set-Content -LiteralPath $stdout -Value $output.Result
        Set-Content -LiteralPath $stderr -Value $errors.Result
        Get-Content -LiteralPath $stdout, $stderr | Out-Host
        if ($process.ExitCode -ne 0) { throw "$Step exited with code $($process.ExitCode)" }
        $output.Result | ConvertFrom-Json
    } finally {
        $process.Dispose()
    }
}

$native = Get-CanonicalPath (Resolve-Path -LiteralPath $NativeDir).Path
$suffix = if ($IsWindows) { '.exe' } else { '' }
$libraries = if ($IsWindows) {
    'foundry_local.dll', 'onnxruntime.dll', 'onnxruntime-genai.dll'
} elseif ($IsMacOS) {
    'libfoundry_local.dylib', 'libonnxruntime.dylib', 'libonnxruntime-genai.dylib'
} else {
    'libfoundry_local.so', 'libonnxruntime.so', 'libonnxruntime-genai.so'
}
$expectedLibraries = foreach ($library in $libraries) {
    $path = Join-Path $native $library
    if (!(Test-Path -LiteralPath $path -PathType Leaf)) {
        throw "SDK archive is missing $library"
    }
    Get-CanonicalPath $path
}
$manifestPath = Join-Path $native 'foundry-local-runtime.json'
if (!(Test-Path -LiteralPath $manifestPath -PathType Leaf)) { throw "SDK archive is missing $manifestPath" }
$manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
if ($manifest.rid -ne $Rid -or $manifest.native.file_name -ne $libraries[0] -or
    (Get-FileHash -LiteralPath $expectedLibraries[0]).Hash -ne $manifest.native.sha256) {
    throw "SDK archive identity does not match $Rid and its native manifest."
}

$properties = @("-p:FoundryLocalNativeBinDir=$native", '-p:RestoreSources=https://api.nuget.org/v3/index.json')
dotnet restore foundry-local-cli.sln @properties
dotnet build foundry-local-cli.sln -c Release --no-restore @properties

$results = (New-Item -ItemType Directory -Force TestResults).FullName
if ($IsMacOS) {
    # Index tests reject symlink ancestors; IPC fixtures need a short socket path.
    $env:TMPDIR = Get-CanonicalPath '/tmp'
}
$bin = "release_$Rid"
$deps = Get-Content "artifacts/bin/Foundry.Daemon/$bin/foundrylocald.deps.json" -Raw | ConvertFrom-Json -AsHashtable
if (@($deps.libraries.Keys | Where-Object { $_ -like 'Microsoft.AI.Foundry.Local/*' -and
        $deps.libraries[$_].type -eq 'project' }).Count -ne 1 -or
    ($deps.libraries.Keys -match '^(Microsoft\.AI\.Foundry\.Local\.Runtime|Microsoft\.ML\.OnnxRuntime[^/]*)/')) {
    throw 'The daemon must use the checkout SDK project without packaged native dependencies.'
}
foreach ($suite in Get-ChildItem tests -Directory -Filter 'Foundry.*.Tests') {
    $name = $suite.Name
    $filter = if ($name -eq 'Foundry.Integration.Tests') {
        if ($IsWindows) {
            'Category=E2E|FullyQualifiedName~SdkLifecycleIntegrationTests'
        } else {
            '(Category=E2E&FullyQualifiedName!~WindowsConsoleCtrlCRecoveryE2ETests)|FullyQualifiedName~SdkLifecycleIntegrationTests'
        }
    } elseif ($name -eq 'Foundry.Core.Tests') {
        'Category=Unit|FullyQualifiedName~IndexSourcesTests'
    } else {
        'Category=Unit'
    }
    $report = Join-Path $results "$name.trx"
    dotnet test "$($suite.FullName)/$name.csproj" -c Release --no-build @properties `
        --filter $filter --results-directory $results --logger "trx;LogFileName=$name.trx"
    [xml]$trx = Get-Content -LiteralPath $report -Raw
    if ([int]$trx.TestRun.ResultSummary.Counters.passed -lt 1) {
        throw "No passing tests in $name"
    }
}

if ($Rid -eq 'linux-x64') {
    $python = if (Get-Command python3 -ErrorAction SilentlyContinue) { 'python3' } else { 'python' }
    & $python -m unittest discover -s packaging -p 'test_*.py' 2>&1 |
        Tee-Object -FilePath (Join-Path $results 'packaging-helpers.log')
}

$stage = $homeDir = $daemonPath = $null
try {
    $smokeId = [guid]::NewGuid().ToString('N')
    $stage = (New-Item -ItemType Directory "artifacts/cli-smoke-$smokeId").FullName
    foreach ($project in 'Foundry.Cli', 'Foundry.Daemon') {
        $output = (Resolve-Path "artifacts/bin/$project/$bin").Path
        foreach ($file in Get-ChildItem -LiteralPath $output -Recurse -File) {
            $relative = [IO.Path]::GetRelativePath($output, $file.FullName)
            $destination = Join-Path $stage $relative
            if (Test-Path -LiteralPath $destination) {
                if ((Get-FileHash -LiteralPath $destination).Hash -ne (Get-FileHash -LiteralPath $file.FullName).Hash) {
                    throw "CLI and daemon outputs disagree on $relative"
                }
            } else {
                New-Item -ItemType Directory -Force (Split-Path $destination) | Out-Null
                Copy-Item -LiteralPath $file.FullName -Destination $destination
            }
        }
    }
    $redirect = (Get-Content -LiteralPath (Join-Path $stage 'foundry_local.native.cfg') -Raw).Trim()
    if ($redirect -cne $native) { throw "Daemon redirect targets '$redirect', expected '$native'" }
    if (Get-ChildItem -LiteralPath $stage -Recurse -File |
        Where-Object Name -Match '^(lib)?(foundry_local|onnxruntime).*\.(dll|dylib|so)(\..*)?$') {
        throw 'Test apphosts must load the native libraries from the SDK archive, not the staging directory.'
    }

    $cli = Join-Path $stage "foundry$suffix"
    $daemonPath = Get-CanonicalPath (Join-Path $stage "foundrylocald$suffix")
    $homeDir = (New-Item -ItemType Directory (Join-Path ([IO.Path]::GetTempPath()) "fl-$($smokeId.Substring(0, 10))")).FullName
    $smokeEnvironment = @{
        FOUNDRY_HOME = $homeDir
        FOUNDRYLOCAL_HOME = $homeDir
        FOUNDRY_CLI_SMOKE = '1'
        FOUNDRY_CLI_SMOKE_PIPE = $smokeId
        XDG_RUNTIME_DIR = $null
    }

    $startArgs = @('server', 'start', '--port', '0', '--idle-timeout', '1')
    $null = Invoke-SmokeCli 'start' $startArgs

    $discovery = Join-Path $homeDir 'daemon.json'
    $info = Get-Content -LiteralPath $discovery -Raw | ConvertFrom-Json
    $daemon = Get-Process -Id $info.pid -ErrorAction SilentlyContinue |
        Where-Object { $_.Path -and (Get-CanonicalPath $_.Path) -eq $daemonPath }
    if (!$daemon) { throw 'The CLI did not start the staged daemon.' }
    if (!$IsWindows -and [int](/bin/ps -o pgid= -p $daemon.Id) -ne $daemon.Id) {
        throw 'CLI-launched daemon did not detach from the CLI process group.'
    }
    $url = $info.web_urls[0]
    if (!$url) { throw 'The daemon did not start the SDK web service.' }
    $models = Invoke-RestMethod "${url}/catalogs/local/v1/models" -TimeoutSec 20 -NoProxy
    if ($models.object -ne 'list' -or $null -eq $models.data -or @($models.data).Count -ne 0) {
        throw 'Expected an empty native local catalog.'
    }

    $mapped = if ($IsWindows) {
        $daemon.Modules.FileName
    } elseif ($IsMacOS) {
        /usr/sbin/lsof -a -p $daemon.Id -d txt -Fn | Where-Object { $_ -clike 'n/*' } |
            ForEach-Object { $_.Substring(1) }
    } else {
        Get-Content "/proc/$($daemon.Id)/maps" | ForEach-Object {
            if ($_ -match '\s(/.*)$') { $Matches[1] }
        }
    }
    $mappedLibraries = $mapped | Sort-Object -Unique | Where-Object {
        (Split-Path -Path $_ -Leaf) -match '^(lib)?(foundry_local|onnxruntime)' -and
        (Test-Path -LiteralPath $_ -PathType Leaf)
    } | ForEach-Object { Get-CanonicalPath $_ }
    foreach ($expected in $expectedLibraries) {
        $found = if ($IsWindows) { $mappedLibraries -contains $expected } else { $mappedLibraries -ccontains $expected }
        if (!$found) { throw "Daemon did not map SDK archive library $expected." }
    }
    if (!$IsWindows) {
        $duplicateInfo = [Diagnostics.ProcessStartInfo]::new($daemonPath, '--port 0')
        $duplicateInfo.UseShellExecute = $false
        foreach ($entry in $smokeEnvironment.GetEnumerator()) {
            if ($null -eq $entry.Value) { [void]$duplicateInfo.Environment.Remove($entry.Key) }
            else { $duplicateInfo.Environment[$entry.Key] = $entry.Value }
        }
        $duplicate = [Diagnostics.Process]::Start($duplicateInfo)
        try {
            if (!$duplicate.WaitForExit(5000)) { $duplicate.Kill(); throw 'Duplicate daemon did not exit promptly.' }
            if ($duplicate.ExitCode -ne 75 -or !$daemon -or $daemon.HasExited -or
                (Get-Content -LiteralPath (Join-Path $homeDir 'daemon.json') -Raw | ConvertFrom-Json).pid -ne $daemon.Id) {
                throw 'Duplicate daemon did not preserve the active daemon and its discovery file.'
            }
        } finally {
            $duplicate.Dispose()
        }
    }

    try {
        $null = Invoke-RestMethod "$url/shutdown" -Method Post -TimeoutSec 20 -NoProxy
    } catch [System.Net.Http.HttpRequestException] {
        # The daemon may close the connection before the SDK sends the acknowledgement.
        $cause = $_.Exception.GetBaseException()
        if ($_.Exception.HttpRequestError -ne [System.Net.Http.HttpRequestError]::ResponseEnded -and
            !($cause -is [System.Net.Sockets.SocketException] -and
              $cause.SocketErrorCode -eq [System.Net.Sockets.SocketError]::ConnectionReset)) {
            throw
        }
    }
    if (!$daemon.WaitForExit(35000) -or (Test-Path -LiteralPath $discovery)) {
        throw 'HTTP shutdown did not exit the daemon and clear its discovery file.'
    }
    $status = Invoke-SmokeCli 'status-after-http-shutdown' @('server', 'status')
    if ($status.running -ne $false -or $status.state -ne 'not_running') {
        throw 'The CLI did not report the daemon stopped after HTTP shutdown.'
    }
    $blockedConfigHome = New-Item -ItemType Directory (Join-Path $homeDir 'blocked-config')
    $logs = New-Item -ItemType Directory (Join-Path $blockedConfigHome.FullName 'logs')
    $date = [DateTime]::Now.ToString('yyyy-MM-dd', [Globalization.CultureInfo]::InvariantCulture)
    $blockedLog = New-Item -ItemType Directory (Join-Path $logs.FullName "foundry_local_$date.log")
    $smokeEnvironment['FOUNDRYLOCAL_HOME'] = $blockedConfigHome.FullName
    $status = Invoke-SmokeCli 'start-with-blocked-sdk-log-file' $startArgs
    $replacement = Get-Content -LiteralPath $discovery -Raw | ConvertFrom-Json
    if (!$status.running -or $replacement.pid -eq $daemon.Id -or !$replacement.web_urls[0] -or
        !(Test-Path -LiteralPath $blockedLog.FullName -PathType Container)) {
        throw 'The CLI did not start a replacement daemon with a blocked SDK log file.'
    }
    if (!$IsWindows) {
        $daemon = Get-Process -Id $replacement.pid -ErrorAction SilentlyContinue |
            Where-Object { $_.Path -and (Get-CanonicalPath $_.Path) -eq $daemonPath }
        if (!$daemon) { throw 'The CLI did not launch the staged daemon after HTTP shutdown.' }
        /bin/kill -TERM $daemon.Id
        $deadline = [DateTime]::UtcNow.AddSeconds(35)
        while (((Test-Path -LiteralPath (Join-Path $homeDir 'daemon.json')) -or
                (Test-Path -LiteralPath (Join-Path $homeDir 'daemon.sock'))) -and [DateTime]::UtcNow -lt $deadline) {
            Start-Sleep -Milliseconds 100
        }
        if ((Test-Path -LiteralPath (Join-Path $homeDir 'daemon.json')) -or
            (Test-Path -LiteralPath (Join-Path $homeDir 'daemon.sock'))) {
            throw 'SIGTERM did not complete daemon shutdown and clear discovery and socket files.'
        }
    }
    "PASS: CLI loaded the SDK archive for $Rid, queried the native local catalog, and restarted with a blocked SDK log file." |
        Tee-Object -FilePath (Join-Path $results 'checkout-sdk-smoke.log')
} finally {
    if ($daemonPath) {
        try {
            $processes = Get-Process foundrylocald -ErrorAction SilentlyContinue |
                Where-Object { $_.Path -and (Get-CanonicalPath $_.Path) -eq $daemonPath }
            foreach ($process in $processes) {
                Stop-Process -InputObject $process -ErrorAction SilentlyContinue
                if (!$process.WaitForExit(5000)) { Write-Warning "Test daemon $($process.Id) did not exit." }
            }
        } catch {
            Write-Warning "Could not clean up the test daemon: $_"
        }
    }
    foreach ($directory in $homeDir, $stage) {
        if ($directory) { Remove-Item -LiteralPath $directory -Recurse -Force -ErrorAction Continue }
    }
}
