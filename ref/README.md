# Build references

`ArchiSteamFarm.dll` and `SteamKit2.dll` are compile-time references taken from the generic ASF release matching the version this plugin targets. They are intentionally not committed — ASF ships them at runtime.

Run `tools/fetch-refs.ps1` from the repository root to download the pinned version into this folder before building:

```powershell
./tools/fetch-refs.ps1
```

Update the `$AsfVersion` value in that script and the `Version` in `ASF-BulkMatch.csproj` together when targeting a new ASF release.
