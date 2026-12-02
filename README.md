# CS2 Map Proto

Godot 4.7 (C#) tool for blocking out Counter-Strike 2 layouts quickly: draw corridors, floors, obstacles and pits,
then export straight to a Hammer `.vmap` (and optionally compile it so `map <name>` works in CS2 right away).

Download a build from the [releases](https://github.com/basilicon/cs2-map-proto/releases) and unpack it. The `maps`
folder has sample layouts.

- **Windows**: run `CS2MapProto.exe`.
- **Linux** (x64): run `CS2MapProto.x86_64`.
- **macOS**: open `CS2MapProto.app`. It isn't notarized, so the first time macOS blocks it: allow it under System
  Settings > Privacy & Security > Open Anyway.

On Linux and macOS you can draw layouts and export `.vmap` files, but compiling (and converting to binary DMX) needs
CS2's Workshop Tools, which only run on Windows. CS2's materials and models show wherever its files are installed.

To run it from source, open the folder in Godot 4.7.2 mono and press Play (F5). Everything is C#; the only non-C# file is the preview shader.

## Concepts (all in Hammer units, Z up)

| Shape | What it builds |
|---|---|
| **Path** | Polyline + width. Each point has its own Z; segments between different Z become ramps. Same-height parts are merged into one floor. |
| **Floor** | Extra walkable polygon at an elevation (sites, open areas). Merged with paths at that height. |
| **Obstacle** | Solid block from its elevation up by Height. Warns if lower than 65u (jumpable). |
| **Pit** | Hole cut from the floor at its elevation. Height = depth of a floor + liner walls below; 0 = bottomless. |
| **Ceiling** | Roof slab over the floor at its elevation. Height = clearance up to its underside. Warns below 72u (can't stand). |
| **Area** | Builds nothing; marks a volume from its elevation up by Height. Set **Bomb site** to A or B to export it as a `func_bomb_target` trigger (A is written first, which is how CS2 names the sites). |
| **Surface** | Builds nothing of its own; paints the floors inside it with a CS2 material (see [Surfaces](#surfaces-cs2-materials)). |
| **Prop** | A CS2 model placed in the map, exported as a `prop_static` (see [Props](#props-cs2-models)). |
| **Light** | A point light (`light_omni2`). The sun and skybox are map settings (see [Lighting](#lighting-sun-sky-and-lights)). |
| **Decal** | A CS2 decal or overlay (crosswalk, lane line, graffiti, poster) laid on a floor or wall (see [Decals](#decals-and-overlays)). |
| **Spawns** | `info_player_terrorist` / `info_player_counterterrorist`. |

Perimeter walls are generated around everything walkable. Each wall takes its height from the floor next to it
(floor height + wall height), so walls follow ramps and stay low beside low corridors. Any stretch of wall can be
given its own height or material with the Wall tool (see [Wall sections](#wall-sections-walls-of-their-own)).

### Overpasses and stacked levels

Floors, paths and ramps can pass over each other: a bridge across a corridor, a balcony over a site, a corridor
under a ramp. Two walkable surfaces count as one level when their heights are less than 88u apart (72u player
height + the floor thickness): a step, or a ramp meeting a floor, and no wall goes between them. Surfaces further
apart are separate levels:

- the upper one gets walls (railings) along its edges where it passes over the lower one, standing on its own floor;
- the lower one keeps its walls underneath, up to the underside of what's above;
- outer walls next to a stacked level take that level's height, so a bridge's walls don't slope down to the corridor below.

A path side with its wall switched off stays open on its own level only. A drop of 88u or more between two floors
that touch (a ledge) is walled on both sides the same way; switch the path side off to leave it open. Floors that
overlap with less than 88u between them get a warning, since nobody fits in between. The demo layout has an
overpass crossing its covered corridor.

Editing stacked layouts follows the working elevation (Drawing section, PgUp/PgDn while drawing):

- shapes a level or more away from it (88u) are drawn faint, and clicks pick shapes on the working level first;
- where shapes overlap, click the selected one again (without dragging) to select the next shape under the cursor;
- the top view leaves out geometry that starts a level or more above it, so a corridor under a bridge stays
  visible; raise the working elevation (Ctrl+wheel in the top view) to see and edit the bridge. The free camera always shows everything.

### Ceilings

A path can have its own roof: tick **Ceiling** in the path's wall settings and set the clearance. That roof follows
ramps and the elevation profile, and it reaches over the walls on both sides. A **Ceiling** region roofs whatever
it covers, for example a room or part of a site. Walls under a roof meet it: they're raised or cut down to the
roof's underside and the roof rests on them, so there's no gap and nothing pokes through. Ceilings show in the free camera only; the top view draws
just their outlines.

### Surfaces (CS2 materials)

The **Surface** tool (9) puts real CS2 materials on floors, read straight from the game's own paks
(`game\csgo\pak01_dir.vpk`; any CS2 install Steam knows about, preferring the one the export target is in).

- **Paint** (the default mode): **click a floor** to paint all of it with the current material. Clicking a part
  that's already painted repaints just that part.
- **Clip** (the Paint / Clip bar under the tool chip, or **X**): **drag a line across a floor** (or click its two
  ends) to split it in two along that line, like Hammer's clipping tool. The cut runs across wherever the line
  touches the floor, wall to wall, and stops there: the far arm of an L the line would also cross stays whole. Each
  part keeps its material until you paint it; clipping bare floor gives parts with the floor material. Clip again to
  make more parts, then switch back to Paint and click each one.
- The first click opens the **material browser**: about 3,000 world materials with thumbnails. Search by words of
  the path (`dust floor`, `concrete`, `tile`), narrow by folder, double-click or **Use material**. Painting uses the
  last material chosen; change it (or the selected part's) with the **Material** button in the inspector.

Surfaces have no point markers: they follow the floor, and clipping is how they're reshaped. Select one with the
Select tool by clicking its outline. **Reach up** in the inspector also paints steps and ramps up to that far above
the surface (0 = that floor height only).

Floors are split exactly along a surface's outline, so each painted part is its own mesh with the material on its
top face; ramp faces take the material of the surface over their centre. Where surfaces overlap, the one added last
wins. The viewport shows the material's colour texture at its Hammer scale (texture scale 0.25), and the export writes
texture coordinates for the real texture size, so Hammer and CS2 tile it the same way. Without a CS2 install the
browser is empty, but surfaces in a layout file still export.

The **Build** section also has the map's default materials: **Floor**, **Wall**, **Obstacle** and **Ceiling material**.
Click one to choose a CS2 material in the same browser (the viewport shows its texture on everything built with it);
right-click resets it to the dev default. Surfaces still paint over the floor material.

A path or floor region can have walls of its own: select it and click **Wall material** in the inspector (shown
faded while the shape uses the map's wall material; right-click goes back to it). Each wall takes the material of the
shape whose edge it stands along, on both of its faces, so a white-tiled subway corridor can open onto a plaza with
storefront walls. Where two shapes meet, the wall changes material at the corner between their edges.

An obstacle can have its own material too (a fire engine and the steps next to it no longer have to share one):
select it and click **Material** (faded while it uses the map's **Obstacle material**; right-click goes back). With the
Obstacle tool and nothing selected, the same field sets the material of the next obstacle you draw.

Every material field has a **texture scale** under it (Hammer units per texel: 0.25 is Hammer's default, 0.5 makes
the texture twice as big): surfaces, a shape's own wall material, and the four build defaults. The viewport and the
export both use it, and texture coordinates now follow the texture's real width *and* height, so non-square textures
are no longer squashed.

### Wall sections (walls of their own)

Walls are still built for you around everything walkable, but any stretch of them can be made into a wall of its own,
with its own height and material. The **Wall** tool (K) does it:

- **Pick** (the default mode): **click a wall** to select its stretch: one side of a path between two of its points,
  or one edge of a floor region. The inspector then has its **Wall height** (above the floor) and **Material**. Both
  are shown faded while they follow the shape (the path side's height and wall profile, the shape's wall material);
  change them to give the stretch its own. Set the height back to the shape's to follow it again; right-click the
  material to go back to the shape's. A height of **0 leaves an opening**: no wall along that stretch (it's drawn as an
  outline at the floor, and clicking the outline picks it again).
- **Split** (the Pick / Split bar under the tool chip, or **X**): **click a wall where it should be cut in two**
  (snapped to the grid along the wall). Both parts keep the settings of the stretch they came from; switch back to
  Pick and click each to change them. Split as often as you like to make a doorway-sized opening or a taller piece in
  the middle of a corridor wall.
- **Del** removes the selected section, so that stretch goes back to its shape's walls.

Sections belong to their shape, not to a spot on the map: they're stored as a range along the path (or the floor's
outline) and one side of it, so moving, curving or widening the path keeps them where they were along it, and adding
or removing a point keeps them on the same stretch. A section reaching a path's free end also takes its half of the
end wall. Under a roof (a covered path or a ceiling) a wall keeps meeting the roof whatever its own height; its
material still applies. With the Wall tool active every section's outline shows, so you can see where walls were cut.

### Wall patterns (Pattern Designer)

A **pattern** textures a wall with several materials at once, in a repeating arrangement: glass windows in a steel
frame for a skyscraper, concrete floor slabs between brick, pillars along a facade. A wall section or an obstacle can
have one: select it (Wall tool / Select tool) and pick it in the inspector's **Pattern** field, or choose
**New pattern...** there to start one (a steel frame with dark glass windows). **Design...** opens the
**Pattern Designer**:

- **Patterns** (left): the map's patterns, with how many walls and obstacles use each; New, Duplicate, Delete, and
  the name. Deleting one takes it off everything using it.
- **Preview** (middle): 768 x 512u of wall with the pattern on it, with the real CS2 textures at their texture scale and
  a ruler every 128u. The layer being edited is outlined.
- **Base** (right): the material wherever no layer covers the wall (the frame).
- **Layers**: each lays one material over the base, repeating as a **grid of panels**, **horizontal bands** or
  **vertical bands**. Set how often it repeats (**Every** across / up), the panel or stripe **Width** / **Height**,
  where the first one **Starts**, and optionally a height range (**Only from** / **Up to**: e.g. no windows on the
  ground floor). Later layers cover earlier ones; Add copies the selected layer, Up / Down reorder.
- **Use on selection** puts the pattern on the selected wall section or obstacle. The designer stays open beside
  the viewport, so you can pick walls with the Wall tool while it's up; every change rebuilds the map and is undoable.

On the built walls each vertical face is cut along the panel and stripe edges, and each piece gets its material: the
pattern runs from the face's left end (seen from outside) along it, and up from the floor the wall stands on (an
obstacle's elevation), so each side of a building starts its windows from its corner. The wall's top keeps the
section's material or the pattern's base.

A layer's **Recess** sets its pieces back into the wall (windows: about 6u), with the base material on the reveals
around them. Recesses are for looks only: the wall's collision stays flat across them (that patch of the face is
exported as `toolsnodraw`: solid, so players and bullets meet the flat wall, but not drawn), and the recess behind it
is a separate mesh without collision. Nobody can stand on a sill or get caught in a window. A recess goes at most half
the wall's thickness (16u walls: 7.5u; thicken walls in the Build section for deeper ones) or, on an obstacle, half
its narrowest side. New patterns start with their windows 6u deep. Patterns are saved in the
layout file and exported as ordinary faces with their materials.

### Props (CS2 models)

The **Prop** tool (0) places real CS2 models, read from the same paks as the materials (about 13,000 models: crates,
barrels, cars, doors, foliage, each map's set pieces...; weapons, characters and UI models are left out).

- **Click** to place the current model at the working elevation (snapped to the grid). The first click opens the
  **prop browser**: search by words of the path (`crate`, `dust barrel`, `car`), narrow by folder (`props/de_dust`,
  `de_inferno`...), double-click or **Use model**. Thumbnails are rendered from the models themselves as they load.
  A ghost of the model follows the cursor; **R** / **Shift+R** turns it by 15°.
- **Floor / Wall** (the bar under the tool chip, or **X**): in Wall mode a click mounts the model on the wall under
  the cursor, for fire escapes, signs, AC units and lamps. It faces out of the wall (a model's front is its +X, Source's
  convention; **R** turns it relative to the wall for models made the other way round), its base goes at the height
  you point at, snapped to the grid along the wall, and it's pushed out until the back of its bounds touches the wall.
  In the top view, where you can't point at a wall's face, it takes the wall nearest the cursor and the working
  elevation as the height.
- With the Select tool, **click a prop's model** to select it (its box is outlined), drag to move it (Shift+drag or
  PgUp/PgDn for height), **R** / **Shift+R** to rotate it, **Ctrl+D** to duplicate it, Del to delete it. The inspector
  has its **Model** (click to swap it for another), Z, Yaw and Scale.
- With the Prop tool active and nothing selected, the inspector's **Model** field shows (and changes) the model it places.

The viewport shows each model's highest level of detail with its colour textures. The export writes a `prop_static`
per prop (`model`, yaw as `angles`, scale as the transform's `scales`), and a compile bakes them into the map like
Hammer does. Without a CS2 install the browser is empty and props show as boxes, but props in a layout file still export.

### Path profiles

With a path selected, the **Path profile** panel under the viewport edits a curve over the path's length (left = first point,
right = last point). Pick which value it controls:

| Curve | Meaning |
|---|---|
| Width | Multiplier of the path width (0.25x-3x) |
| Elevation | Offset added to the points' heights (-256..256u); a bump turns that stretch into a smooth ramp |
| Wall height | Multiplier of the wall height (0x = no wall along that stretch) |

Click the graph to add a key, drag keys, right-click a key to remove it. Editing a curve switches it on; the
checkbox toggles it and Reset flattens it. Curves are saved in the layout file.

### Decals and overlays

The **Decal** tool (O) lays CS2's decal and overlay materials (about every material in a `decals` or `overlays`
folder, or named like one: crosswalks, parking stripes, graffiti, posters, signs, stains) over floors and walls.

- **Floor / Wall** (the bar under the tool chip, or **X**): Floor puts the decal flat on the floor (or obstacle top,
  or ramp) under the cursor; Wall puts it on the wall under the cursor, facing out of it. In the top view, where you
  can't point at a wall's face, Wall picks the wall nearest the cursor at the working elevation and hangs the decal
  64u above it (change its Z in the inspector). Positions snap to the grid along the surface; Alt places freely.
- The first click opens the browser of decal materials. A new decal is as big as its texture at Hammer's default
  scale; **R** / **Shift+R** turns the next one (or the selected one) by 15°. An outline shows where it will go.
- A selected decal has its material, Z, width, height and rotation. Dragging slides it over its own surface (a wall
  decal stays on its wall), Ctrl+D duplicates it, Del deletes it.

Each decal exports as a one-face mesh 0.5u off its surface with the texture stretched over it exactly once, with no
collision and no shadows (Hammer's overlay meshes). The viewport shows the texture with its transparency.

### Lighting (sun, sky and lights)

Every map gets a sun (`light_environment`) and a skybox (`env_sky`), set in the **Lighting** section (Select tool,
nothing selected):

- **Sun**: on/off, **pitch** (degrees below the horizon; 90 = noon overhead, low = long shadows), **yaw** (the compass
  direction the light travels towards: 0 = east, 90 = north), colour, brightness and shadows. **Sky light** and its
  level are the flat sky colour that fills the shadows (`skycolor` / `skyintensity`).
- **Skybox**: on/off, the sky material (click to choose one of CS2's skyboxes, right-click for the default) and its
  brightness.

The **Light** tool (L) places point lights (`light_omni2`): click to put one at the inspector's **Height** above the
working elevation. A selected light has its Z, colour, brightness (lumens), range and shadows; drag it like a spawn
(Shift = vertical), Ctrl+D duplicates it. Its range shows as a circle on the working plane, and a line drops from it
to the working elevation so it can be found from above.

The viewport is lit the same way: the sun's direction, colour and brightness, the sky light, and each point light with
its colour and range (Godot can only approximate CS2's baked result, so judge brightness in game). Lights are baked,
so they only show in CS2 after a compile with **Bake lighting** (Export section); the export also adds a lightmap
resolution volume (`toolslightmapres`) around the map so the bake doesn't warn about one.

## Layout

- **Top bar**: file name (with an *unsaved* marker), undo/redo, Top/Free camera switch, the File menu (new, open, save, save as) and **Export .vmap**.
- **Tool rail** (left): the tools, coloured like their shapes in the viewport, with their hotkeys.
- **Inspector** (right): a card naming the selection, then only the properties that apply to it. With nothing selected it shows the
  active tool's settings for what it places next (path width, spawn yaw, prop model, surface material); the map's own
  settings (Walls, Build, Export) only with the Select tool. Drawing (working elevation, grid) always shows. Sections fold away.
- **Viewport chips**: current tool, working elevation and grid (top left); build warnings (top right, click for the list; hidden when there are none).
- **Status bar**: hints and results, last export time, cursor position (and Δz while dragging vertically).

## Controls

| Key | Action |
|---|---|
| 1-9, 0 | Select, Path, Floor, Obstacle, Pit, Ceiling, T spawn, CT spawn, Surface, Prop |
| L | Light tool: click to place a point light |
| O | Decal tool: click a floor or wall (X switches Floor / Wall) |
| K | Wall tool: click a wall to give its stretch its own height or material (X switches Pick / Split) |
| X (Prop tool) | Switch between placing on floors and mounting on walls |
| Prop tool: click | Place the current model (the first click opens the prop browser) |
| R / Shift+R | Rotate the selected prop, spawn or decal (or the next prop / decal to place) by 15° |
| Ctrl+D | Duplicate the selected prop, light or decal |
| Surface tool: click a floor | Paint it (or the clipped part of it) with the current material |
| Surface tool: X, then drag across a floor | Clip: split the floor in two along the line |
| Tab | Toggle top-down (ortho) / free fly camera |
| Middle-drag, Space+drag, WASD | Pan (top-down) / move (free) |
| Wheel | Zoom (top-down) / move towards the cursor (free) |
| Right mouse (free cam) | Hold to look; Q/E down/up; wheel while holding = fly speed |
| Click / drag a marker | Select & move a point (snapped; hold Alt for off-grid) |
| Click the selection again | Where shapes overlap (a bridge over a corridor), select the next one under the cursor |
| Click a path / region line | Select the **whole shape**: drag, PgUp/PgDn, width, Z, C and Del then apply to all its points |
| Shift+drag, PgUp/PgDn, Shift+wheel | Vertical offset of selection (or the working elevation while drawing) |
| Ctrl+wheel (top view) | Working elevation up / down by one grid step, even with a selection (walks through stacked levels) |
| Ctrl+drag a marker | Move just that point, unwelding it from paths that share its position |
| Ctrl+click a line | Insert a point |
| Right-click a marker | Delete it (placed point, draft point, spawn; on a curve handle it makes the point sharp). In free cam use a quick click. |
| Right-click empty space / Enter | Finish drawing; Backspace removes last draft point; Esc cancels |
| Path tool: click an existing path point | Start from / snap to it: from an end point it **extends** that path, elsewhere it starts a **branch** |
| B | Branch (or extend) from the selected path point |
| "Endpoint depth" field | With a path's first or last point selected: how far the floor runs past that end (0 = stop at the point). Separate per end and independent of width. |
| "Corner" buttons | How the path turns at the selected point (or every point of a selected path): **Sharp** (edges meet in a point; corners sharper than ~30° are bevelled), **Bevel** (cut straight), **Round** (arc), **Smooth** (Bezier curve; drag the pink handles to shape it) |
| C | Toggle the selected point (or whole path) between Smooth and its Sharp/Bevel/Round style |
| Del / Shift+Del | Delete point / whole shape |

Path points that sit exactly on top of each other (branch junctions, joined ends) are welded: dragging one moves all of them.
| Ctrl+Z / Ctrl+Y | Undo / redo |
| Ctrl+S, Ctrl+E | Save layout (.json), export .vmap |
| F | Frame everything |

## Export

Set the export target to `...\Counter-Strike Global Offensive\content\csgo_addons\<addon>\maps\<name>.vmap`
(use the CS2 install that has the Workshop Tools). Clicking **Export .vmap** with no target set opens a file
picker in that folder and exports as soon as you choose a file.

There are two files per map, and they update separately:

| File | Who reads it | Updated by |
|---|---|---|
| `content\csgo_addons\<addon>\maps\<name>.vmap` | Hammer | Every export. Reopen it in Hammer to see changes (Hammer doesn't reload open files). |
| `game\csgo_addons\<addon>\maps\<name>.vpk` | The game (`map <name>`) | Only a compile: tick **Compile after export**, or build the map in Hammer. |

Saving in Hammer overwrites the `.vmap`; the next export from this tool overwrites Hammer's edits.

- The `.vmap` is written as text DMX (keyvalues2). Valve's `dmxconvert` and `resourcecompiler` both accept it.
- **Convert to binary** runs CS2's `dmxconvert.exe` so the file matches what Hammer saves itself.
- **Compile after export** runs `resourcecompiler -world -phys -fshallow` (no lighting bake, a few seconds). Then launch CS2 with Workshop Tools for that addon and run `map <name>`.
- **Bake lighting** adds `-bakelighting` (512 lightmaps, fast quality) to that compile, so the sun and lights show in game. It takes longer (seconds for a small map).

Headless: `Godot_..._console.exe --headless --path . -- --export <layout.json|demo> <out.vmap> [--compile]`
(more in [docs/tooling.md](docs/tooling.md)).

## Plugins

Add-ons live outside the editor as their own assemblies (`plugins/<Name>/<Name>.dll`) and are loaded at startup.
Their commands appear in a **Tools** menu in the top bar, which stays hidden when no plugin is installed. They can
read the layout, render it off screen (preview, depth and semantic passes from any camera), and keep their own data
in the layout file.

- [docs/plugins.md](docs/plugins.md): writing a plugin, the API, off-screen capture, data, UI, shipping.
- [docs/tooling.md](docs/tooling.md): command-line export, screenshots, and testing plugins without the UI.

## Code map

- `src/Model` – the document (JSON-serialisable).
- `src/Geometry` – `MapBuilder` turns the document into closed meshes (Clipper2 for 2D booleans, hole bridging + ear clipping, convex face merge).
- `src/Cs2` – read-only access to CS2's assets: VPK reader, compiled material / texture (`.vmat_c`, `.vtex_c`) decoding, the world material list; compiled models (`.vmdl_c`): binary KV3, meshoptimizer vertex / index decoding, the prop model list.
- `src/Export` – DMX keyvalues2 writer, `.vmap` (CMapRootElement / CMapMesh / half-edge CDmePolygonMesh) exporter, CS2 tool runner.
- `src/Plugins` – plugin API (`PluginApi.cs`), loader, and `EditorHost` (the editor side of the API).
- `src/Editor` – Godot nodes: `EditorRoot` (input, tools, undo), `EditorUi` (`[Export]` bindings to the premade controls in `scenes/Main.tscn`, found by unique name), camera, preview, overlay.
- `ui/` – `editor_theme.tres` (the dark theme, set as the project's custom theme; style variations such as `RailButton`, `SegmentButton`, `Chip`) and the SVG icons.
