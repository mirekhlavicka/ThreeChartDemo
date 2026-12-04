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

All three modes run on the rectangle [X min, X max] x [Y min, Y max], optionally cut down to a domain
given by inequalities (button "Constraints…", see [Domain constraints](#domain-constraints)). Switching the mode also sets
mode-specific defaults for X/Y divisions, T max and T divisions. Choosing an example does the same, with
the example's own values where it has them.

### Function f(x, y, t)

Any formula of x, y, t, evaluated on a uniform grid every frame, or on adaptive meshes precomputed for
every time step (optionally in parallel in Web Workers).

### Heat equation u_t = u_xx + u_yy

* Initial value u(x, y, T min) = f(x, y), homogeneous Neumann boundary condition (du/dn = 0, insulated walls),
  or Dirichlet u = g_D(x, y, t) on chosen boundary parts (see "Boundary conditions" below).
* Space: cotangent Laplacian with lumped (mixed Voronoi) mass matrix, Δ ≈ M^-1 L (`Meshing/CotangentLaplacian`).
* Time: Explicit Euler, u^(n+1) = (I + dt Δ) u^n. Stable for dt < 2 / λmax, so dt ~ h²
  (λmax is estimated by the Gershgorin bound; the app computes the needed substeps per frame).
* The mesh (uniform, or adaptive on the initial f) is fixed; all frames are computed before playback.

### Wave equation u_tt + γ u_t = u_xx + u_yy

* Initial value u(x, y, T min) = f(x, y), initial velocity u_t(x, y, T min) = g(x, y),
  homogeneous Neumann boundary condition (waves reflect from free walls), or Dirichlet u = g_D(x, y, t)
  on chosen boundary parts (fixed or driven edges, see "Boundary conditions" below). Wave speed is 1.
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
  * f and g must be compatible with the boundary conditions:
    * ∂f/∂n = 0 on Neumann parts, holes included;
    * f = g_D and g = ∂g_D/∂t on Dirichlet parts.

    Otherwise the exact solution starts with a kink along the boundary. The kink travels inward and
    disperses into ripples that never die out (nothing damps them). This looks like numerical noise, but the
    scheme stays stable and energy-conserving; only convergence drops from O(h²) to about O(h).
    Measured with a ring pulse at a hole: rms error 0.058 / 0.015 / 0.0024 (compatible) vs. 0.107 / 0.042 / 0.012
    (incompatible) at 30 / 60 / 120 divisions. The examples keep pulses away from walls and holes, and start
    driven edges with sin(ωt)·(1 − exp(−t²)), so u and u_t start at 0.
  * the dispersion error grows with time (≈ h²·t), and scattering on holes makes it look irregular. For long
    runs, use more divisions.
* Check: the "standing eigenmode" example has the exact solution cos(x/2) cos(y/2) cos(t/√2)
  (on [0, 2π]² the error drops ~4x when the divisions are doubled).

Points where f (or g) is undefined (NaN, ∞, e.g. `if(x*x + y*y <= 2, sqrt(-1), ...)`) become holes:
insulated in heat mode, reflecting obstacles in wave mode.

Deep links: `?mode=heat`, `?mode=wave`, `?sample=<example name>`, `?constraints=<constraint example name>` (e.g. `?mode=wave&constraints=Disk%20with%20two%20holes`).
An example defines the whole problem: formulas, divisions and time range, and also its domain (constraints)
and its Dirichlet boundary parts. So `?sample=` alone brings them all. `?constraints=` overrides the domain
and drops the example's boundary conditions, which belonged to the other boundary.

## Boundary conditions (heat and wave mode)

The "Boundary conditions…" button draws the boundary of the current domain (rectangle or constraints),
split into parts at its corners. A closed curve without corners is one part. Click a part, in the drawing
or in the list, to give it a Dirichlet condition u = g_D(x, y, t) with its own formula; the formula may
use x, y and t. The other parts keep the homogeneous Neumann condition. Dirichlet parts are drawn red in
the 3D view.

* Each condition is stored as a point and a formula (`Models/DirichletCondition`), and applies to the
  boundary part nearest to that point. The dialog stores the part's midpoint. This survives a change of
  the divisions, and examples can define conditions by hand.
* A condition farther than 5 % of the domain size from every part is ignored, for example after the
  rectangle changed. The info box reports it. Changing the constraints clears the conditions.
* `Services/DirichletBoundary` assigns every boundary edge of the final mesh to the part it lies on.
  This holds after adaptive refinement too, because refinement only bisects boundary edges. Both end
  vertices of an edge on a Dirichlet part become Dirichlet vertices. So a corner between a Dirichlet part
  and a Neumann part is a Dirichlet vertex.
* g_D is evaluated only at the frame times, and interpolated linearly in time inside the substeps.
* Heat: after each Euler step the Dirichlet vertices are overwritten by g_D. Frame 0 shows g_D(t₀) on them.
* Wave:
  * after each leapfrog step, u = g_D(t + dt) on the Dirichlet vertices, and their half-step velocity
    becomes (u_new − u_old) / dt, so the neighbours see a consistent motion;
  * at the start, their velocity is (g_D(t₀ + Δt_frame) − g_D(t₀)) / Δt_frame instead of g;
  * with a time-independent g_D the energy is still conserved, because a fixed rim does no work. A
    time-dependent g_D drives the membrane and changes the energy.
* Checks:
  * walls at u = ±1 give a steady linear profile, exact up to float precision;
  * an annulus with u = 1 on the inner ring and u = 0 on the outer ring, compared with ln(6/r)/ln 3: the
    error is 0.0057, 0.0015 and 0.0004 at 20, 40 and 80 divisions;
  * a drum with a fixed rim: the energy drift is 0.77 % at 30 divisions and 0.20 % at 60.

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

1. initial mesh: uniform grid (X/Y divisions), each cell cut into two triangles (`Meshing/TriMesh.CreateGrid`),
   or the mesh of the constrained domain (`Meshing/DomainMesher`), used as it is,
2. f evaluated in the vertices,
3. each triangle: |f(centroid) - mean of vertex values| > epsilon  ->  put on the refine list,
4. each triangle on the list that is still flagged is refined by longest-edge bisection with
   longest-edge propagation (`TriMesh.Refine`); triangles divided as a side effect lose their flag,
5. steps 3-4 repeat at most "Max refinements" times (or until nothing is flagged / "Max triangles" is reached).

In wave mode step 3 is also done for g (with epsilon relative to the range of g).

In the function-mode animation loop each precomputed mesh is sent whole to ThreeJS (`setMesh`).
In heat and wave mode the mesh is fixed, so only heights and colours are sent (`updateMesh`).

## Domain constraints

Button "Constraints…" opens a dialog for a system of inequalities in x and y, combined with `and`, `or`
and brackets (`and` binds stronger than `or`), e.g. `(x*x + y*y < 36 and x < 0) or y > 0`
(half disk ∪ upper half). The formulas are NCalc, so use `pow(x, 2)` or `x*x`. Empty = the whole rectangle.
The resulting mesh is the initial mesh of every mode (uniform, adaptive, heat, wave); the rest of the
code does not know how it was made. Its boundary is insulated in heat mode and a reflecting wall in wave mode
(the natural homogeneous Neumann condition of the cotangent Laplacian), unless Dirichlet conditions are set.

Algorithm (`Meshing/DomainExpression`, `Meshing/DomainMesher`):

1. Parsing: each inequality `L < R` becomes a leaf g = (L) - (R), true where g < 0; `L > R` is the same leaf
   negated. Identical leaves are shared (at most 60).
2. Uniform grid of the rectangle. Every vertex carries a bit set of the curves it lies on
   (one bit per leaf curve g = 0, plus one per side of the rectangle).
3. For each leaf g in turn: every edge whose end values of g have opposite signs is cut at the root of g
   (Illinois / regula falsi). A root closer than 0.2 of the edge to an end vertex moves (snaps) that vertex
   onto the curve instead, if this flips no triangle, crosses no earlier curve and keeps the vertex on its
   earlier curves. A new vertex on edge A-B lies on curves (A ∩ B) ∪ {g}, so points where two curves meet
   appear by themselves. Cut triangles are split into 2 or 3 triangles. Afterwards no triangle crosses g = 0.
4. Each triangle now has a fixed sign of every leaf, so the logical tree says whether it is inside; outside
   triangles are dropped.
5. Boundary: the boundary edges (one triangle) are chained into closed loops with the domain on the left.
   An edge lies on the curve shared by its end vertices. A boundary vertex between edges of two different
   curves is a corner: a 2D Newton method moves it exactly onto the intersection. The loops are split into
   parts at the corners. Each part keeps the label of its curve (e.g. "x*x + y*y = 36"); remeshing keeps
   track of the parts, and the boundary conditions dialog shows them.

The cut mesh only serves to find the boundary: its triangles next to the boundary are poor (boundary
vertices land wherever the curve crosses a grid edge, 0.24 h to 1.24 h apart). So the domain is remeshed
(`Meshing/DomainMesher.Remesh.cs`, `Meshing/Delaunay.cs`):

6. Each part is resampled evenly by arc length (spacing h = min(Δx, Δy)) and the points are projected onto
   the curve by Newton's method along the gradient. A closed loop without corners is resampled as a whole.
7. Curvature refinement: a segment is halved (midpoint projected onto the curve) while the curve is farther
   than 0.02 h from its chord.
8. Every boundary segment is made "Gabriel": no other point in the circle with the segment as diameter,
   otherwise it is halved. Such a segment is always an edge of the Delaunay triangulation.
9. Interior points: an equilateral lattice with spacing h, inside the domain and at least 0.7 h from the
   boundary (and from the diametral circles of the segments).
10. Incremental Delaunay triangulation (Bowyer–Watson) of all points. Orientation and in-circle tests use
    floating point with an error bound and fall back to exact integer arithmetic when it is too close to call.
    Boundary segments are marked as constraints, inside / outside triangles are found by a flood fill.
11. Ruppert-style refinement: a triangle with an angle below 25° gets its circumcentre inserted; if that point
    would encroach a boundary segment, the segment is halved instead (midpoint on the curve). Triangles with
    an edge shorter than h / 16 are left alone (sharp corners).
12. Smoothing of interior vertices (3 passes): a move to the average of the neighbours is kept only if it
    improves the worst angle around the vertex.

Result: every angle ≥ 25° in all examples (before remeshing: down to 3°), boundary vertices on the exact
curves. The last mesh is cached (the adaptive function mode needs the same initial mesh for every frame).
Not handled yet: kinks inside one inequality (from abs, min, max…) are rounded, and features smaller than
the grid step can be missed.
