# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## What this is

A fully client-side Blazor WebAssembly app (single project, `ThreeChartDemo/`) that plots animated 3D surfaces with ThreeJS. Three modes (`ChartSettings.Mode`, enum `ChartMode`):
- **Function mode**: an NCalc formula f(x, y, t), on a uniform grid or adaptively refined meshes.
- **Heat mode**: solves u_t = Δu (homogeneous Neumann BC) with Explicit Euler and a cotangent Laplacian, starting from u(x, y, t₀) = f(x, y).
- **Wave mode**: solves u_tt + γu_t = Δu (homogeneous Neumann BC) with leapfrog (Störmer–Verlet, velocity form) and the same cotangent Laplacian, from u = f(x, y) and u_t = g(x, y). Explicit Euler must not be used here (unconditionally unstable for waves).

It deploys as static files to GitHub Pages (`.github/workflows/deploy.yml`, on push to `master`).

## Commands

```bash
dotnet build ThreeChartDemo.slnx
dotnet run --project ThreeChartDemo            # dev server, see Properties/launchSettings.json
dotnet publish ThreeChartDemo/ThreeChartDemo.csproj -c Release -o publish   # static output in publish/wwwroot
```

- The SDK is pinned in `global.json` (.NET 11, `net11.0`).
- AOT + SIMD are **enabled** for Release in the `.csproj`. So a Release publish needs `dotnet workload install wasm-tools` (CI installs it), and it is slow.
- There are no tests and no linter configured.
- No npm or bundler. ThreeJS 0.186.0 and its addons load from jsDelivr through the `importmap` in `wwwroot/index.html`. Keep the empty `<script type="importmap"></script>` there too: .NET fills it in at build time.
- Hosting in a sub-folder means changing `<base href="/" />`. CI rewrites it to `/ThreeChartDemo/` and adds `.nojekyll`.

## Architecture

**Split of responsibilities:** C# does all the math (parsing, evaluation, meshing, PDE, colour mapping). `wwwroot/js/scene.js` only renders. `App.razor` (UI plus orchestration, ~580 lines) imports `scene.js` as a JS module. It passes buffers as raw byte arrays (`ToBytes` of float/uint spans), which JS reinterprets as `Float32Array`/`Uint32Array`. JS entry points: `setMesh` (new topology), `updateMesh` (positions/colors, optional indices), `nextFrame` (awaits requestAnimationFrame and drives the C# animation loop), plus toggles and query-param helpers.

**Surface types.** After "Create graph", `App.razor` holds exactly one of these (`_builder`, `_adaptive` or `_pde`):
- `Services/SurfaceMeshBuilder`: uniform grid. One mesh, heights recomputed every frame. The display range only grows (seeded by `EstimateRange`) so the surface doesn't "breathe". It also owns `BoxSize` and the `Colormap` shared by the others.
- `Services/AdaptiveSurface`: refinement is too slow for the animation loop, so **every time step's mesh is precomputed** up front. Each frame is sent whole via `setMesh`. Frames are independent and can be built in parallel in Web Workers.
- `Services/PdeSurface` (abstract base of `HeatSurface` and `WaveSurface`): the mesh (uniform, or adaptive on the initial values only) and the sparse matrices are built once. Time evolution runs single-threaded, all frames are stored, the display range is taken over all frames, and playback sends positions/colors only.
  - `HeatSurface`: Explicit Euler, CFL dt < 2/λmax (Gershgorin bound `MaxRowAbsSum`), i.e. dt ~ h².
  - `WaveSurface`: leapfrog, CFL dt ≤ 2/√λmax, i.e. dt ~ h. Adaptive mesh refines on f **and** g (`AdaptiveMesher.BuildMeshAsync(f, g, …)`, each against ε · its own range). Reports discrete energy E = ½vᵀMv + ½uᵀKu per frame as a quality check.

**Meshing (`Meshing/`).** `TriMesh` holds the grid creation and longest-edge bisection refinement with propagation. `AdaptiveMesher` refines while |f(centroid) − mean of vertex f| > ε·range, up to Max refinements / Max triangles. `CotangentLaplacian` contains `CsrMatrix` and builds the Laplacian for heat mode and for optional Laplacian smoothing. The README's "Adaptive meshing" section describes the algorithm step by step.

**Web Workers** (`SpawnDev.BlazorJS.WebWorkers`): each worker is another full copy of this app. Consequences:
- `Program.cs` adds the `App` root component only when `JS.IsWindow`, and uses `BlazorJSRunAsync()` instead of `RunAsync()`.
- Worker entry points must be `public static` (e.g. `AdaptiveSurface.BuildFrameInWorkerAsync`), because they are invoked by name.
- Data crossing the worker boundary is packed into `FrameDto`: a plain class with settable properties and byte-array payloads.
- Workers are used only for adaptive function mode. Heat and wave modes are always single-threaded.

**UI responsiveness:** the browser main thread is single. Long loops call `TimeSlicer.YieldIfNeededAsync()` (yields every ~40 ms so progress repaints). In workers it is constructed with `int.MaxValue`, so it never yields.

**Formulas:** `FunctionEvaluator` wraps NCalc. Built-in function names are case-insensitive, and the constants `pi` and `e` are provided. `^` is not power: use `pow(x, 2)`. In heat and wave modes `t` is rejected. NaN/∞ points (of f, or of g in wave mode) become holes (insulated in heat mode, reflecting in wave mode).

**Other behaviour:** function-mode animation ping-pongs t between T min and T max. Heat and wave modes loop forward. Deep links: `?mode=heat|wave` and `?sample=<example name>` (the examples are the `FunctionExamples`/`HeatExamples`/`WaveExamples` arrays of `Example` records in `App.razor`; wave examples also carry g). Settings and validation live in `Models/ChartSettings`.
