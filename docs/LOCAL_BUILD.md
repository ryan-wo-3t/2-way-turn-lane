# Local Windows build and inspection

Use a disposable city and disable any subscribed copy of this development mod. No game assemblies or third-party binaries belong in this repository.

## Prerequisites

1. A licensed Cities: Skylines II PC installation. The owner's installation updated from **1.6.4f1** to **1.7.0f1** on 2026-12-02. The local build succeeded against the installed 1.7.0f1 assemblies. See LOCAL_VERIFICATION.md for the earlier 1.6.4f1 assembly snapshot; its hashes do not describe the updated installation.
2. Install the official CS2 Modding Toolchain through the game's options. Keep its `CSII_TOOLPATH`, managed-path and postprocessor environment configuration. Open a fresh PowerShell after installation.
3. Install .NET SDK 8. The verified official imports target **net48**; reference assemblies restore through NuGet. The official postprocessor separately requires a .NET 6 runtime. SDK 8 alone does not satisfy it. An isolated runtime can live under ignored `work/dotnet6`; Build-Local.ps1 uses it if present or accepts `-RuntimeRoot`.
4. Let the matching licensed Unity Editor finish importing/compiling the official Unity mod project. Both `Library/ScriptAssemblies/Unity.Entities.CodeGen.dll` and `Unity.Burst.dll` must exist. A green project-install check alone did not establish this on the owner's machine.
5. Use the installed Road Builder DLL for local play. The staged cleanup build references 0.8.2.0. See the [integration review](ROAD_BUILDER_INTEGRATION.md) for the separately inspected upstream revision. A source build may also require Node/npm for its UI. Do not commit dependency DLLs.

## Offline tests

```powershell
git clone https://github.com/ryan-wo-3t/2-way-turn-lane.git
Set-Location 2-way-turn-lane
git switch main
dotnet --info
dotnet build tests/Twtl.Core.Tests/Twtl.Core.Tests.csproj -c Release
dotnet run --project tests/Twtl.Core.Tests -c Release --no-build
dotnet run --project tests/Twtl.Core.Tests -c Release --no-build -- --experiment
```

## Checking the public Road Builder API

Road Builder's [public source omits KEYS.cs](https://github.com/JadHajjar/RoadBuilder-CSII/blob/ceae1d9b1163825f1511a790c2b0b9c97588a948/.gitignore#L365), which its online service uses. The C# compiler can emit the assembly's public signatures without compiling those method bodies. This checks API compatibility only. Never deploy the reference DLL or use it for a playtest.

Run these PowerShell commands from an isolated copy of TWTL. Keep Road Builder in a separate sibling directory so it does not inherit this project's build settings. The wrapper stages a TWTL build inside the copy. Use the installed dependency for regular builds.

```powershell
git clone https://github.com/JadHajjar/RoadBuilder-CSII.git ../RoadBuilder-CSII
if ($LASTEXITCODE) { throw "Road Builder clone failed" }
git -C ../RoadBuilder-CSII checkout --detach ceae1d9b1163825f1511a790c2b0b9c97588a948
if ($LASTEXITCODE) { throw "Road Builder checkout failed" }
$rb = (Resolve-Path ../RoadBuilder-CSII/RoadBuilder).Path
dotnet msbuild "$rb/RoadBuilder.csproj" -restore -target:Compile -p:Configuration=Release `
    -p:ProduceOnlyReferenceAssembly=true -p:ProduceReferenceAssembly=false -p:DebugType=none
if ($LASTEXITCODE) { throw "Road Builder reference build failed" }
$reference = "$rb/obj/Release/net48/RoadBuilder.dll"
[Reflection.AssemblyName]::GetAssemblyName($reference).FullName
./scripts/Build-Local.ps1 -RoadBuilderAssembly $reference
```

## Local game build

The local wrapper discovers the official toolchain through saved user environment variables or the current process environment and requires exactly one installed RoadBuilder.dll candidate, or an explicit path:

```powershell
./scripts/Build-Local.ps1
# If more than one Road Builder copy exists:
./scripts/Build-Local.ps1 -RoadBuilderAssembly 'C:\actual\path\RoadBuilder.dll'
# After closing the game, explicitly deploy to the official local mod directory:
./scripts/Build-Local.ps1 -Deploy
```

Default builds stage under ignored `artifacts/local-mods/TwoWayTurnLane`; they do not replace the game's development mod. The wrapper checks dependency paths, preserves the exact official reference list, runs official IL/Burst processing through a native argument array, then stages output. This avoids the Windows shell's command-length and ampersand parsing problems. Compilation failures are real compatibility failures, not permission to invent API stubs.

The verified staged output includes `TwoWayTurnLane.dll`, **`Twtl.Core.dll`**, debug symbols and official native platform outputs. Do not ship RoadBuilder.dll or Game/Unity/Colossal DLLs. Enable Road Builder separately. No IDE is required by the verified command-line build. Do not publish.

Record metadata without copying proprietary implementation:

```powershell
./scripts/Inspect-GameApi.ps1 -RoadBuilderAssembly 'C:\actual\path\RoadBuilder.dll'
```

## First local checks

1. Start a new disposable city with only Road Builder and TWTL. Save a baseline. Confirm no extra lane appears with the research opt-in off.
2. Preserve the `TwoWayTurnLane` mod log. `[API]` lists the observed Game.dll version/MVID and signatures. Capture the main-menu display version independently.
3. Enable **Expose closed research corridor**. In Road Builder, find **TWTL Research Corridor CLOSED 3m**. If it never appears, inspect prefab timing/discovery; do not insert it into private dictionaries as a blind workaround.
4. Place a compatible test road with the research section. Verify the section contributes **zero** vehicle lanes and no through paths. This is the expected safe closed behaviour, not a functional TWLTL acceptance result.
5. Select the segment, then enable **Capture selected road once**. The flag resets and logs lane IDs with generations, curves, car lane data, native reservation data, overlap entries and lane objects, with truncation counts, simulation frame and capture time. Up to 32 lane objects also include available native car navigation/current-lane/motion/transform data; these observations do not classify route intent automatically.
6. Test upgrade, deletion, reload and disabling in copies of the disposable save. Record road reconstruction differences; do not assume removal is harmless.

Continue with the bidirectional experiment protocol in [TEST_PLAN.md](TEST_PLAN.md). Do not alter a real city or expose a drivable two-way corridor before native braking, route restrictions and entry control are proven.
