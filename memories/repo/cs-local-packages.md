# Testing C# samples with a local SDK package

The [C# samples](../../samples/cs/) pin the published SDK in
[`Directory.Packages.props`](../../samples/cs/Directory.Packages.props) and restore from NuGet.org.

To try a local build, pack from `sdk/cs/`:

```powershell
dotnet pack src/Microsoft.AI.Foundry.Local.csproj -c Release -o ../../local-packages -p:IsPacking=true
```

In a disposable copy of the samples, add the local package directory as a NuGet source, map
`Microsoft.AI.Foundry.Local` to it, and pin the version printed by `dotnet pack`. Leave other
dependencies mapped to NuGet.org. Packing alone does not change which package the samples restore.
The local managed package also needs a native runtime built from the same source, or a matching
runtime package configured with `FoundryLocalRuntimeVersion`.
