# ThreeChartDemo - Blazor WebAssembly + NCalc + ThreeJS

Animated 3D surface chart of f(x, y, t), or of the solution of the heat or wave equation,
fully client side, hostable on any static web server.

* Visual Studio 2026 (or .NET 11 SDK, see `global.json`): open `ThreeChartDemo.slnx`, press F5.
* Parser: NuGet `NCalc` (pure managed, works in WebAssembly), built-in functions are case-insensitive.
* ThreeJS 0.186.0 + OrbitControls from jsDelivr CDN via `importmap` in `wwwroot/index.html`. No npm, no Vite.
* C#: parsing, grid evaluation, meshing, PDE solvers, mesh + colours. JS (`wwwroot/js/scene.js`): rendering only.
* Animation: in function mode t runs from T min to T max and back, forever (ping-pong);
  in heat and wave mode it loops T min -> T max. Speed = time steps per second.

## Modes

All three modes run on the rectangle [X min, X max] x [Y min, Y max]. Switching the mode also sets
mode-specific defaults for X/Y divisions, T max and T divisions. Choosing an example does the same, with
the example's own values where it has them.

### Function f(x, y, t)

Any formula of x, y, t, evaluated on a uniform grid every frame, or on adaptive meshes precomputed for
every time step (optionally in parallel in Web Workers).

### Heat equation u_t = u_xx + u_yy

* Initial value u(x, y, T min) = f(x, y), homogeneous Neumann boundary condition (du/dn = 0, insulated walls).
* Space: cotangent Laplacian with lumped (mixed Voronoi) mass matrix, Δ ≈ M^-1 L (`Meshing/CotangentLaplacian`).
* Time: Explicit Euler, u^(n+1) = (I + dt Δ) u^n. Stable for dt < 2 / λmax, so dt ~ h²
  (λmax is estimated by the Gershgorin bound; the app computes the needed substeps per frame).
* The mesh (uniform, or adaptive on the initial f) is fixed; all frames are computed before playback.

### Wave equation u_tt + γ u_t = u_xx + u_yy

* Initial value u(x, y, T min) = f(x, y), initial velocity u_t(x, y, T min) = g(x, y),
  homogeneous Neumann boundary condition (waves reflect from the walls). Wave speed is 1.
* Optional damping γ ≥ 0 (γ = 0: energy is conserved).
* Space: the same cotangent Laplacian and lumped mass as the heat equation.
* Time: leapfrog (Störmer–Verlet) in velocity form (`Services/WaveSurface`):

      v^(n+1/2) = ((1 - γ dt/2) v^(n-1/2) + dt Δu^n) / (1 + γ dt/2)
      u^(n+1)   = u^n + dt v^(n+1/2)

  Second order, symplectic (no energy drift), one sparse matrix-vector product per step.
  Stable for dt ≤ 2 / sqrt(λmax), so dt ~ h: far fewer substeps than the heat equation.
  Explicit Euler would be unconditionally unstable here (each mode is an oscillator with eigenvalues ±iω).
* Start: v^(-1/2) = g - dt/2 (Δf - γ g), so the first step is second order too.
* The info box shows the discrete energy E = ½ vᵀMv + ½ uᵀKu (K = -L) and its maximum relative drift.
  A larger drift means the mesh is too coarse for the waves.
* Adaptive mesh: refined once on **both** f and g (a triangle is refined when either is not resolved,
  each relative to its own range), then fixed in time. Moving fronts are not followed: this is fine for
  smooth data or short times; otherwise use a finer uniform mesh.
* Things to expect:
  * no dissipation, so steps and kinks (e.g. the square block example) leave ripples. The discrete waves
    are dispersive: short waves travel too slowly. Use ~10-20 vertices per wavelength.
  * no maximum principle: u may leave the range of f (the display range is taken over all frames).
  * with Neumann walls the mean of u changes linearly when the mean of g is not 0:
    ∫u dx dy = ∫f + t ∫g (see the "velocity kick" example).
  * in 2D a wave leaves a decaying tail behind its front (no sharp Huygens principle).
* Check: the "standing eigenmode" example has the exact solution cos(x/2) cos(y/2) cos(t/√2)
  (on [0, 2π]² the error drops ~4x when the divisions are doubled).

Points where f (or g) is undefined (NaN, ∞, e.g. `if(x*x + y*y <= 2, sqrt(-1), ...)`) become holes:
insulated in heat mode, reflecting obstacles in wave mode.

Deep links: `?mode=heat`, `?mode=wave`, `?sample=<example name>`.

## Publish (static files)

Requires the `wasm-tools` workload (see AOT below).

    dotnet publish ThreeChartDemo/ThreeChartDemo.csproj -c Release -o publish

Upload the content of `publish/wwwroot` to any static host.
Sub-folder hosting: change `<base href="/" />` in `index.html`.

## AOT (recommended for animation)

Release builds use AOT compilation and SIMD (`RunAOTCompilation` / `WasmEnableSIMD` in the `.csproj`),
so a Release publish needs the WebAssembly build tools once:

    dotnet workload install wasm-tools

AOT makes the numeric code much faster, but the Release publish is slower and the download bigger.
To turn it off, remove or comment out that `PropertyGroup` in the `.csproj`.

## Formula syntax

Variables `x`, `y`, `t`; constants `pi`, `e`; functions sin, cos, tan, sqrt, abs, exp, log, pow, ...
Power is `pow(x, 2)` (the `^` operator is not power in NCalc).
The initial values f(x, y) and g(x, y) of the heat and wave equations must not use `t`.

## Adaptive meshing

Tick "Adaptive mesh" in the UI. In function mode a separate mesh is built for every time step (before the
animation starts). In heat mode one mesh is built on f, and in wave mode one mesh on f and g:

1. uniform grid (X/Y divisions), each cell cut into two triangles (`Meshing/TriMesh.CreateGrid`),
2. f evaluated in the vertices,
3. each triangle: |f(centroid) - mean of vertex values| > epsilon  ->  put on the refine list,
4. each triangle on the list that is still flagged is refined by longest-edge bisection with
   longest-edge propagation (`TriMesh.Refine`); triangles divided as a side effect lose their flag,
5. steps 3-4 repeat at most "Max refinements" times (or until nothing is flagged / "Max triangles" is reached).

In wave mode step 3 is also done for g (with epsilon relative to the range of g).

In the function-mode animation loop each precomputed mesh is sent whole to ThreeJS (`setMesh`).
In heat and wave mode the mesh is fixed, so only heights and colours are sent (`updateMesh`).
