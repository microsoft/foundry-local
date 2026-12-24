// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Foundry.Core.LocalIndex;

namespace Foundry.Core.Tests.LocalIndex;

[Trait("Category", "Unit")]
public sealed class IndexStorageTests
{
    [Fact]
    public async Task Create_WindowsInterruptedWriteLeavesOwnerOnlyTemporaryFile()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        const string workerPathVariable = "FOUNDRY_INDEX_STORAGE_CRASH_TEST_PATH";
        const string secret = "private source passage";
        var workerPath = Environment.GetEnvironmentVariable(workerPathVariable);
        if (workerPath is not null)
        {
            var stream = IndexStorage.CreateTemporaryFile(workerPath);
            stream.Write(Encoding.UTF8.GetBytes(secret));
            stream.Flush(flushToDisk: true);
            // Exit without disposing the stream or running the save's cleanup.
            Environment.Exit(0);
            return;
        }

        var root = Path.Combine(Path.GetTempPath(), "foundry-index-storage-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var directorySecurity = new DirectorySecurity();
            directorySecurity.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            directorySecurity.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            directorySecurity.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null),
                FileSystemRights.ReadAndExecute, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
            new DirectoryInfo(root).SetAccessControl(directorySecurity);
            var path = Path.Combine(root, "docs.json.interrupted.tmp");
            var start = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            start.ArgumentList.Add("vstest");
            start.ArgumentList.Add(typeof(IndexStorageTests).Assembly.Location);
            start.ArgumentList.Add("--TestCaseFilter:FullyQualifiedName=" +
                typeof(IndexStorageTests).FullName + "." + nameof(Create_WindowsInterruptedWriteLeavesOwnerOnlyTemporaryFile));
            start.Environment[workerPathVariable] = path;
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            Assert.True(File.Exists(path), await output + await error);
            Assert.Equal(secret, await File.ReadAllTextAsync(path));
            var security = new FileInfo(path).GetAccessControl(AccessControlSections.Access);
            Assert.True(security.AreAccessRulesProtected);
            var rule = Assert.Single(security.GetAccessRules(includeExplicit: true, includeInherited: true,
                typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>());
            Assert.Equal(identity.User, rule.IdentityReference);
            Assert.Equal(AccessControlType.Allow, rule.AccessControlType);
            Assert.Equal(FileSystemRights.FullControl, rule.FileSystemRights);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
