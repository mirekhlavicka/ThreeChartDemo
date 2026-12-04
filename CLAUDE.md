# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## What this is

A fully client-side Blazor WebAssembly app (single project, `ThreeChartDemo/`) that plots animated 3D surfaces with ThreeJS. Three modes (`ChartSettings.Mode`, enum `ChartMode`):
- **Function mode**: an NCalc formula f(x, y, t), on a uniform grid or adaptively refined meshes.
- **Heat mode**: solves u_t = Δu (homogeneous Neumann BC, or Dirichlet u = g_D(x, y, t) on chosen boundary parts) with Explicit Euler and a cotangent Laplacian, starting from u(x, y, t₀) = f(x, y).
- **Wave mode**: solves u_tt + γu_t = Δu (same boundary conditions) with leapfrog (Störmer–Verlet, velocity form) and the same cotangent Laplacian, from u = f(x, y) and u_t = g(x, y). Explicit Euler must not be used here (unconditionally unstable for waves).

It deploys as static files to GitHub Pages (`.github/workflows/deploy.yml`, on push to `master`).

## Commands

```bash
dotnet build ThreeChartDemo.slnx
dotnet run --project ThreeChartDemo            # dev server, see Properties/launchSettings.json
dotnet publish ThreeChartDemo/ThreeChartDemo.csproj -c Release -o publish   # static output in publish/wwwroot
```

- The SDK is pinned in `global.json` (.NET 11, `net11.0`).
- AOT + SIMD are **enabled** for Release in the `.csproj`. So a Release publish needs `dotnet workload install wasm-tools` (CI installs it), and it is slow.
- There are no tests and no linter configured. Numerics were checked with a throwaway console project (outside the repo, in the session scratchpad) that compiles `Meshing/*.cs`, `Models/*.cs` and `Services/*.cs` except `AdaptiveSurface.cs`/`FrameDto.cs` (they need the Blazor/worker packages), references NCalc, and calls `HeatSurface`/`WaveSurface.BuildAsync` directly. Frames were read via reflection (`PdeSurface._frames`). The UI was checked with `playwright-core` driving the installed Edge (`channel: 'msedge'`) against `dotnet run`. The dev server listens on http://localhost:65255 (launch profile) or :5000.
- Shell: Git Bash on Windows. Python is not installed. Perl is (bundled with Git). Beware `/` or `{}` inside `s///` replacement text; prefer the Edit tool for prose.
- No npm or bundler. ThreeJS 0.186.0 and its addons load from jsDelivr through the `importmap` in `wwwroot/index.html`. Keep the empty `<script type="importmap"></script>` there too: .NET fills it in at build time.
- Hosting in a sub-folder means changing `<base href="/" />`. CI rewrites it to `/ThreeChartDemo/` and adds `.nojekyll`.

## Architecture

**Split of responsibilities:** C# does all the math (parsing, evaluation, meshing, PDE, colour mapping). `wwwroot/js/scene.js` only renders. `App.razor` (UI plus orchestration, dialogs and example data, ~1150 lines) imports `scene.js` as a JS module. It passes buffers as raw byte arrays (`ToBytes` of float/uint spans), which JS reinterprets as `Float32Array`/`Uint32Array`. JS entry points: `setMesh` (new topology), `updateMesh` (positions/colors, optional indices), `nextFrame` (awaits requestAnimationFrame and drives the C# animation loop), plus toggles and query-param helpers.

**Surface types.** After "Create graph", `App.razor` holds exactly one of these (`_builder`, `_adaptive` or `_pde`):
- `Services/SurfaceMeshBuilder`: the initial mesh (uniform grid or constrained domain), not refined. One mesh, heights recomputed every frame. The display range only grows (seeded by `EstimateRange`) so the surface doesn't "breathe". It also owns `BoxSize` and the `Colormap` shared by the others.
- `Services/AdaptiveSurface`: refinement is too slow for the animation loop, so **every time step's mesh is precomputed** up front. Each frame is sent whole via `setMesh`. Frames are independent and can be built in parallel in Web Workers.
- `Services/PdeSurface` (abstract base of `HeatSurface` and `WaveSurface`): the mesh (uniform, or adaptive on the initial values only) and the sparse matrices are built once. Time evolution runs single-threaded, all frames are stored, the display range is taken over all frames, and playback sends positions/colors only.
  - `HeatSurface`: Explicit Euler, CFL dt < 2/λmax (Gershgorin bound `MaxRowAbsSum`), i.e. dt ~ h².
  - `WaveSurface`: leapfrog, CFL dt ≤ 2/√λmax, i.e. dt ~ h. Adaptive mesh refines on f **and** g (`AdaptiveMesher.BuildMeshAsync(f, g, …)`, each against ε · its own range). Reports discrete energy E = ½vᵀMv + ½uᵀKu per frame as a quality check.

**Initial mesh / domain constraints.** Every mode gets its initial mesh from `DomainMesher.CreateInitialMeshAsync(settings, …)`: the uniform grid (`TriMesh.CreateGrid`), or, when `ChartSettings.Constraints` is set (dialog "Constraints…"), the mesh of the domain given by inequalities with and/or (`DomainExpression` parses it into a tree of leaves g = L − R). `DomainMesher` cuts the grid along each leaf curve (snapping near roots), drops outside triangles, and takes only the boundary from that: loops split into parts at corners (placed with a 2D Newton method). `DomainMesher.Remesh.cs` then rebuilds the mesh: boundary resampled by arc length and refined by curvature (points projected onto the curves by Newton), equilateral lattice inside, constrained Delaunay (`Delaunay.cs`, Bowyer–Watson with exact fallback predicates), Ruppert refinement to a 25° minimum angle, and angle-preserving smoothing. Smooth boundaries only: kinks inside one leaf get rounded. Hash sets/dictionaries keyed by `(a << 32) | b` must use `PairKey.Comparer` (the default long hash `a ^ b` collides badly and made things quadratic). The result is a plain `TriMesh` (`TriMesh.FromTriangles`), and the rest of the code does not know how it was made. The last result is cached in a static field (per worker, too). `SurfaceMeshBuilder` therefore takes a `TriMesh` instead of indexing a grid. The boundary is also returned as `BoundaryPart`s: polylines between corners, labelled by their curve. `DomainMesher.GetBoundaryPartsAsync` returns these parts, or the 4 sides when there are no constraints.

**Dirichlet BC (heat/wave).** `ChartSettings.Dirichlet` is a list of `DirichletCondition` (point X, Y and formula g_D(x, y, t)). Each condition applies to the boundary part nearest to its point; the dialog stores part midpoints. `Services/DirichletBoundary` maps the mesh's boundary edges (`Neighbor < 0`) to parts, which yields the Dirichlet vertices (corners included). Its `ValuesAt(t)` is evaluated at frame times only and interpolated linearly in the substeps.
- Heat overwrites u on these vertices after each Euler step.
- Wave overwrites u and sets the half-step v = (u_new − u_old)/dt.
- The edges are drawn red via `scene.js` `setBoundaryLines` (a `LineSegments` sharing the surface's position attribute).
- Changing the constraints clears the conditions.
- The "Boundary conditions…" dialog (heat/wave only) draws the parts as SVG: math coordinates with y negated, clickable polylines. Each checked part has its own formula.

**Wave-mode accuracy (investigated, don't redo).** The leapfrog solver is stable on all domains, holes included: energy is conserved, there are no inverted triangles, and convergence is O(h²) against fine references. Visible "noise" on holed domains has two sources:
- initial data that is **incompatible** with the boundary conditions. This means ∂f/∂n ≠ 0 on Neumann parts or holes, or f ≠ g_D / g ≠ ∂g_D/∂t on Dirichlet parts. It starts a kink front, and convergence drops to O(h);
- dispersion error that accumulates over time (≈ h²·t).

So the wave examples keep pulses away from walls, and driven edges use sin(ωt)·(1 − exp(−t²)). The UI hint and the README explain this.

**Idea postponed by the user:** optional Kelvin–Voigt "ripple damping" u_tt + γu_t = Δu + νΔu_t with ν = α·h, default α = 0. It damps mesh-scale waves ~k² faster than resolved ones. Implement it as Δ(u + ν·v) in the leapfrog step (no extra mat-vec). The energy drift check then no longer applies.

**Meshing (`Meshing/`).** `TriMesh` holds the grid creation and longest-edge bisection refinement with propagation. `AdaptiveMesher` refines while |f(centroid) − mean of vertex f| > ε·range, up to Max refinements / Max triangles. `CotangentLaplacian` contains `CsrMatrix` and builds the Laplacian for heat mode and for optional Laplacian smoothing. The README's "Adaptive meshing" section describes the algorithm step by step.

**Web Workers** (`SpawnDev.BlazorJS.WebWorkers`): each worker is another full copy of this app. Consequences:
- `Program.cs` adds the `App` root component only when `JS.IsWindow`, and uses `BlazorJSRunAsync()` instead of `RunAsync()`.
- Worker entry points must be `public static` (e.g. `AdaptiveSurface.BuildFrameInWorkerAsync`), because they are invoked by name.
- Data crossing the worker boundary is packed into `FrameDto`: a plain class with settable properties and byte-array payloads.
- Workers are used only for adaptive function mode. Heat and wave modes are always single-threaded.

**UI responsiveness:** the browser main thread is single. Long loops call `TimeSlicer.YieldIfNeededAsync()` (yields every ~40 ms so progress repaints). In workers it is constructed with `int.MaxValue`, so it never yields.

**Formulas:** `FunctionEvaluator` wraps NCalc. Built-in function names are case-insensitive, and the constants `pi` and `e` are provided. `^` is not power: use `pow(x, 2)`. In heat and wave modes `t` is rejected in f and g. Dirichlet formulas g_D may use x, y and t. NaN/∞ points (of f, or of g in wave mode) become holes (insulated in heat mode, reflecting in wave mode).

**Other behaviour:** function-mode animation ping-pongs t between T min and T max. Heat and wave modes loop forward. Deep links: `?mode=heat|wave`, `?sample=<example name>` and `?constraints=<constraint example name>` (`ConstraintExamples` in `App.razor`; set when the applied constraints equal an example, removed otherwise) (the examples are the `FunctionExamples`/`HeatExamples`/`WaveExamples` arrays of `Example` records in `App.razor`; wave examples also carry g). An example defines the whole problem: formulas, `Preset` (divisions, T max, T divisions), `Constraints` and `Dirichlet` (both empty by default). So applying it sets all of these and removes `?constraints=`.
- Switching mode always loads the new mode's first example with all its properties, and removes `?sample=` and `?constraints=`. The first heat example deliberately has a hole, so "Constraints (on)" is correct there.
- Most heat and wave examples use constraint domains. The plain-rectangle ones are kept on purpose as checks: the cosine eigenmodes, the linear profile between hot and cold walls, plane-wave reflection, and resonance. Settings and validation live in `Models/ChartSettings`.
