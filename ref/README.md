# Build references

`ArchiSteamFarm.dll` and `SteamKit2.dll` come from the generic ASF release this plugin targets. They are compile-time references only, so they are not committed to the repository. ASF supplies them at runtime.

Run `tools/fetch-refs.ps1` from the repository root to download the pinned version into this folder before building:

```powershell
./tools/fetch-refs.ps1
```

The first build needs network access because these DLLs are not committed. The script verifies `ASF-generic.zip` against the release's `SHA512SUMS` before extracting it.

When you target a new ASF release, bump `$AsfVersion` in `tools/fetch-refs.ps1`, re-run the script, and update the compatibility statement in the main `README.md`. Bump `Version` in `ASF-BulkMatch.csproj` only when you are preparing a plugin release: the release tag must match that version exactly.
