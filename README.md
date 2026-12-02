# Unity GPU grass instancer (URP)

A grass scatterer that draws hundreds of thousands of blades **without a single GameObject per blade**.
I wrote it with Claude as a coding assistant: I defined the requirements (placement on a custom environment mesh, alignment to the surface, cheap culling) and tested and tuned it in the scene.

## How it works

- **Rendering:** `Graphics.DrawMeshInstanced` in batches of up to 1023 instances.
- **Placement:** downward raycasts against the environment's `MeshCollider` inside a configurable area.
- **Alignment:** each blade rotates to the hit normal, with random Y rotation and scale.
- **Variation:** per-instance wind and color values through `MaterialPropertyBlock` arrays.
- **Culling:** batches are grouped into spatial cells, so far-away cells are skipped cheaply.

## Usage

1. Add `GrassInstancer` to an empty GameObject over your terrain mesh (it needs a `MeshCollider`).
2. Assign the blade mesh and a material with **Enable GPU Instancing** checked.
3. Set the area size and density (start low, e.g. 0.5–1 blades per m²).

The wind itself is done in the grass shader (vertex displacement weighted by vertex color, so roots stay planted).
More context: [talartcraft.com/tools](https://talartcraft.com/tools/#grass).
