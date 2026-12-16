# Last Evil Optimizer

![Last Evil Optimizer](preview.jpg)

**Steam Workshop:** https://steamcommunity.com/sharedfiles/filedetails/?id=3857076630


A lightweight **Unity Mod Manager (UMM)** performance optimization mod for **Last Evil** (Steam AppID `823910`, Unity `2019.4.17f1`) that fixes the game's core CPU, GC, UI, physics, and rendering bottlenecks without breaking gameplay or animations.

Compatible with **Unity Mod Manager `0.22.15a` & `0.24.0+`**, **Steam Workshop**, and popular mods such as **GameOptionsMod**.

---

## Why Vanilla Last Evil Stutters (Even on High-End PCs)

Decompiling `Assembly-CSharp.dll`, `Obi.dll`, and inspecting `LastEvil_Data` revealed several severe performance bugs in the shipped build:

| # | Bottleneck in Shipped Game | What This Mod Fixes |
|---|---|---|
| **1** | **Forced Stop-The-World `GC.Collect()` every 31 frames** (`LEFramework.Update()` has an inverted condition `_autoGCWhenFrame_Max > _lastGCFrame` with `Min=30, Max=60`, plus `vSyncCount=0` & `_frameLimit_PC=0` uncapped FPS, freezing fast GPUs 5–10 times/sec across 250K+ loaded objects) | Removes the buggy auto-GC call via IL Transpiler, restores Unity's **Incremental GC** (3 ms time slice), and provides clean VSync / FPS Cap control. |
| **2** | **38,267-vertex CPU `BakeMesh` + 459 KB alloc every frame** (`LEVertexFollower.Refresh()` creates `new Mesh()`, runs CPU `BakeMesh()` on `ActorPC_Body`, copies all 38,267 vertices into a new `List<Vector3>`, and calls `DestroyImmediate(mesh)` every frame just to track 2 vertices — ×4 simultaneously in Prison!) | Replaces full-mesh CPU baking with **exact O(1) 2-vertex bone + BlendShape skinning** (0 bytes allocated per frame; falls back to reusable cached `Mesh`/`List` for non-readable modded meshes). |
| **3** | **Battle UI Canvas rebuilt every single frame** (`BattleFramework.Update()` calls `UpdateHandCards()` → `UIElement_Card.Set()` → `NicerOutline.effectColor` every frame; `NicerOutline.effectColor` lacks an equality guard and unconditionally calls `SetVerticesDirty()`, multiplying text verts 9× and rebuilding the entire Battle Canvas every frame) | Adds the missing equality guard on `NicerOutline.effectColor`, guards `UIUtils.SafeSet*` no-ops, dirty-checks `BattleFramework.UpdateHandCards()` (with 5 Hz safety refresh + instant buff/mana/hand triggers), and caches `SceneUtility.GetBuildIndexByScenePath` & `ImageTable.GetBodyDecal`. |
| **4** | **Windows HID / DirectInput stalls every frame** (`LEInputManager.Tick()` calls `Input.GetJoystickNames()` every frame on Windows, causing multi-ms spikes with Razer/RGB/HID drivers) | Throttles `Input.GetJoystickNames()` to every 2.5s (or disables completely for Mouse + Keyboard). |
| **5** | **Idle Obi Fluid 7-RT full-screen passes & redundant physics** (`ObiFluidRenderer` allocates 7 temporary RenderTextures & blurs the whole screen even with 0 liquid particles; `ObiParticleRenderer` rebuilds meshes on every camera; `ObiSolver.UpdateColliders()` repeats 407+ collider scans once per solver per FixedUpdate; `ObiSkinMeshCollider` recooks PhysX + Oni triangle meshes 50×/sec even with no liquid) | Skips `ObiFluidRenderer`, `ObiParticleRenderer`, idle liquid `ObiSolver`, and `ObiSkinMeshCollider` recooking whenever 0 fluid particles are active/emitting (instantly resumes the exact frame fluid spawns, zero visual loss); deduplicates `ObiSolver.UpdateColliders()` to once per `FixedUpdate`. |
| **6** | **Per-bone `GetComponent` every `LateUpdate`** (`ObjectTransformSyncer.Sync()` walks every outfit bone recursively calling uncached `GetComponent<ObjectTransformSyncer_IgnoreSync>()`) | Caches the `IgnoreSync` check per bone `Transform` instance ID. |
| **7** | **Scene lighting, Water, NGSS & idle UserReporting** (up to 7 active real-time cubemap shadow-casting Point Lights = 42 shadow passes/frame in `deepplace_toturechamber`, Refractive Water rendering 2 extra full-scene cameras, `UserReportingScript` running a per-frame profiler coroutine in Prison/Escape, uncached `LEPPDynamicDOF` / `GameCamera` DOF lookups, per-frame NGSS uniform spam in Customization) | Disables idle `UserReportingScript` coroutine (hotkey `Shift+Alt+B` still works), caches DOF lookups, optimizes NGSS settings, and offers configurable Point Light shadow cap & Water mode override. |

---

## Installation (Players)

### Option A: Steam Workshop (Recommended)
1. Install **Unity Mod Manager** for Last Evil (e.g. via the Workshop UMM installer `2682032040` or UMM `0.22.15a` / `0.24.0+`).
2. Subscribe to [**Last Evil Optimizer**](https://steamcommunity.com/sharedfiles/filedetails/?id=3857076630) on Steam Workshop.
3. Launch Last Evil and press **`Ctrl + F10`** to open Unity Mod Manager and verify `Last Evil Optimizer` is active (green).
4. Optional: Press **`F9`** in-game to toggle the live FPS / frame-time / GC monitor.

### Option B: Manual / GitHub Release Install
1. Download `LastEvilOptimizer-v1.0.0.zip` from **Releases**.
2. Drag and drop the `.zip` into Unity Mod Manager's **Mods** tab, **OR** extract the `LastEvilOptimizer` folder into:
```text
<SteamLibrary>\steamapps\common\LastEvil\Mods\LastEvilOptimizer\
├── LastEvilOptimizer.dll
└── Info.json
```

---

## Configuration & Presets (`Ctrl + F10`)

Every optimization can be toggled individually inside UMM's mod menu, or switched with one click:

* **Recommended (Keep Visuals)** *(default)*: Enables all bug fixes + caps shadow Point Lights to 2 + Reflective water + VSync On.
* **Ultra Performance**: Caps shadow Point Lights to 1, Simple water, disables joystick polling, throttles active fluid mesh collider updates.
* **Code Fixes Only (Zero Visual Changes)**: Keeps vanilla lighting, water, and NGSS untouched while fixing GC, LEVertexFollower, Battle UI, joystick polling, and idle Obi overhead.

> **Compatibility with `GameOptionsMod`**: If you prefer `GameOptionsMod` to control your FPS cap / VSync, simply uncheck **Manage VSync & FPS Cap** in `Last Evil Optimizer`. All other fixes (including `LEVertexFollower` with `GameOptionsMod` BlendShape morphs) work together seamlessly.

---

## Building From Source

### Requirements
* [.NET SDK 8.0+](https://dotnet.microsoft.com/) (or Visual Studio / MSBuild)
* Local Steam installation of **Last Evil**
* **Unity Mod Manager** DLLs (`UnityModManager.dll` and `0Harmony.dll`)

### Build & Package
1. (Optional) Copy `Directory.Build.props.example` to `Directory.Build.props` if your Steam library is not in `C:\Program Files (x86)\Steam`.
2. Build, verify all Harmony patches & IL transpilers, and package for Workshop + GitHub Releases:
```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\package-workshop.ps1
```
Output:
* `dist/workshop/LastEvilOptimizer/` — ready for Steam Workshop (`contentfolder` should point to `dist/workshop/`, which contains the `LastEvilOptimizer/` subfolder matching Last Evil's Workshop convention)
* `dist/LastEvilOptimizer-v1.0.0.zip` — ready for GitHub Releases & UMM drag-and-drop install

---

## Publishing to Steam Workshop

Last Evil's UMM Workshop loader expects each Workshop item's root folder to contain a single mod folder holding `Info.json` and `<ModName>.dll` (matching `Exp_Multiplier`, `GalleryUnlockBypassMod`, and `GameOptionsMod`):

```text
dist/workshop/
└── LastEvilOptimizer/
    ├── LastEvilOptimizer.dll
    └── Info.json
```

1. Copy `scripts/workshop_vdf.template` to `scripts/workshop.vdf` and set `contentfolder` to `dist\\workshop` and `previewfile` to a 16:9 PNG preview image (<1 MB).
2. Upload via SteamCMD:
```text
steamcmd +login <your_steam_username> +workshop_build_item "C:\Users\User\project\LastEvilOptimizer\scripts\workshop.vdf" +quit
```
3. After the first upload, record the returned `publishedfileid` in `workshop.vdf` for future updates.

---

## License

MIT License — see [LICENSE](LICENSE).

Source repository: https://github.com/c3lew/LastEvilOptimizer
