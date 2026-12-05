# Build references

`ArchiSteamFarm.dll` and `SteamKit2.dll` come from the generic ASF release this plugin targets. They are compile-time references only, so they are not committed to the repository. ASF supplies them at runtime.

Run `tools/fetch-refs.ps1` from the repository root to download the pinned version into this folder before building:

```powershell
./tools/fetch-refs.ps1
```

When you target a new ASF release, update `$AsfVersion` in that script and `Version` in `ASF-BulkMatch.csproj` together.
