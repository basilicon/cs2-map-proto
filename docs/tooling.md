# Command-line tooling

The editor can be driven from the command line, for scripted exports and for checking changes (to the editor or
to a plugin) without clicking through the UI. Everything after `--` on Godot's command line goes to the editor.

```powershell
$godot = "D:\path\to\Godot_v4.7.2-stable_mono_win64_console.exe"   # the _console build prints output to the terminal
& $godot --path . -- <editor arguments>
```

Build first (`dotnet build Cs2MapProto.sln`, which also builds the checked-out add-ons): running Godot from the
command line doesn't compile C#.

## Export

```powershell
& $godot --headless --path . -- --export <layout.json|demo> <out.vmap> [--compile] [--bake]
```

Builds the layout (or the built-in demo), writes the `.vmap`, optionally compiles it with CS2's resourcecompiler
(with `--bake`, or the layout's **Bake lighting** setting, the compile also bakes lighting),
prints warnings and the result, and quits (with exit code 1 if the layout can't be loaded or written). This mode runs before the UI starts, so plugins aren't loaded.

## Exporting the editor

The repository has "Windows Desktop", "Linux" and "macOS" export presets (`export_presets.cfg`), writing to
`build/` (ignored by git). They need Godot's 4.7.2 mono export templates.

```powershell
& $godot --headless --path . --export-release "Windows Desktop" build/windows/CS2MapProto.exe
```

The export builds the editor's C# itself, in its own `ExportRelease` configuration; the add-ons under `addons/` are
not built or included. To ship plugins with it, build the solution as usual and copy `plugins/<Name>/` folders to
`build/windows/plugins/` (see [plugins in an exported editor](plugins.md#plugins-in-an-exported-editor)).
The exported executable takes the same arguments as below, after `--`:

```powershell
build\windows\CS2MapProto.exe -- --concept-sketch out\sketch
```

## Releases

GitHub Actions builds every push to `main` and every pull request on Windows, Linux and macOS
(`.github/workflows/build.yml`): it exports the editor, exports every layout in `maps/` with the result, and keeps the
packages with the run for 14 days. Pushing a version tag does the same and, if all three pass, publishes the packages as
a GitHub release (`.github/workflows/release.yml`):

```powershell
git tag v0.1.0
git push origin v0.1.0
```

A tag with a dash (`v0.1.0-beta1`) becomes a pre-release. Releases don't include plugins. When the Godot version
changes, update `GODOT_VERSION` in `build.yml` along with the project.

## Opening a layout

`--load <layout.json>` opens that layout at startup instead of the demo. It combines with every option below.

## Screenshots

These save the editor's own window, for checking how the viewport and UI look:

| Argument | |
|---|---|
| `--screenshot <file.png>` | After 30 frames, save the window to the file and quit. |
| `--free` | Take it with the free (perspective) camera instead of the top view. |
| `--cam px py pz tx ty tz` | Free camera at p looking at t (Hammer units). |
| `--select-path N` | Select path N (0-based) first, which shows its curve handles and the path profile panel. |
| `--profile K` | With `--select-path`, show profile curve K (0 width, 1 elevation, 2 wall height). |
| `--curve-demo` | Turn every interior path point into a smooth (Bezier) point first. |
| `--select-region N` | Select region N (0-based) first, e.g. to see a surface's material in the inspector. |
| `--fill x y` | Run the Surface tool's fill on the floor at Hammer (x, y) first. |
| `--clip ax ay bx by` | Then clip along the line from (ax, ay) to (bx, by) at the working elevation. |
| `--paint x y <material>` | Then a Paint click at (x, y) with that material (top view only). |
| `--wall-click x y [z]` | A Wall tool click where Hammer (x, y, z) is on screen (z defaults to the working elevation; repeatable). In the top view, click just in front of a wall's face. |
| `--wall-split-mode` | Make those clicks split walls instead of picking them. |
| `--wall-height h`, `--wall-material <material>` | Then set them on the selected wall section (0 = an opening). |
| `--select-wall N` | Select wall section N (0-based) first, to see its outline and inspector. |
| `--new-pattern` | Add a starting wall pattern (steel frame with glass windows). |
| `--use-pattern N` | Put pattern N on the selection (`--select-region` of an obstacle, or `--select-wall`); saved again with `--save`. |
| `--pattern-designer [N]` | Open the Pattern Designer (on pattern N). |
| `--place-prop x y z <model> [yaw]` | Add a prop (repeatable); the last one becomes the Prop tool's model. |
| `--select-prop N` | Select prop N (0-based) first, to see its box and inspector. |
| `--place-light x y z` | Add a point light (repeatable). |
| `--select-light N` | Select light N (0-based) first, to see its range and inspector. |
| `--place-decal x y z nx ny nz w h <material> [rotation]` | Add a decal at (x, y, z) facing (nx, ny, nz) (repeatable). |
| `--select-decal N` | Select decal N (0-based) first. |
| `--decal-material <material>`, `--prop-model <model>`, `--mount-wall` | The Decal / Prop tool's material or model, and Wall mode (for `--click-at`, which waits for the model to load). |
| `--click-at x y z` | A left click of the current tool (`--tool`) where that Hammer point is on screen, a few frames in (repeatable). With `--save`, the layout is saved again afterwards. |
| `--prop-browser <search>` | Open the CS2 prop browser with that search (thumbnails render before the shot is taken). |
| `--save <layout.json>` | Save the layout after those edits, e.g. to export it with `--export`. |
| `--tool <name> [--clip-mode]` | Start with that tool (`surface`), optionally in Clip mode. |
| `--material-browser <search>` | Open the CS2 material browser with that search. |

Screenshots wait (up to about 10 seconds) for CS2 textures that are still loading.

```powershell
& $godot --path . -- --load maps/test.json --cam 0 -600 200 0 0 0 --screenshot shot.png
```

These need a window, so leave out `--headless`.

## Testing plugins from the command line

Plugins read the same arguments with `OS.GetCmdlineUserArgs()`, and should offer a mode that runs their main job and
quits, so they can be tested like the editor. A hook that waits a moment for the first layout to load:

```csharp
public void Initialize(IEditorHost host)
{
    var args = OS.GetCmdlineUserArgs();
    int i = Array.IndexOf(args, "--my-plugin");
    if (i >= 0 && i + 1 < args.Length)
        host.UiRoot.GetTree().CreateTimer(1.0).Timeout += async () =>
        {
            int code = 0;
            try { await RunJobAsync(args[i + 1]); }
            catch (Exception e) { GD.PrintErr(e); code = 1; }
            host.UiRoot.GetTree().Quit(code);
        };
}
```

Off-screen captures need the renderer, so plugin tests run **without** `--headless` (a window opens briefly).

Concept sketch, for example:

```powershell
& $godot --path . -- --concept-sketch out\sketch [--no-generate] [--load layout.json]
```

This samples and renders the views into `out\sketch` (renders and `manifest.json`), generates images unless
`--no-generate` is given, prints each view's prompt, and quits.

## Where things go

| | |
|---|---|
| Editor and plugin messages | stdout of the `_console` Godot build. `Plugin loaded: <Name> (<id>) from <dll>` per plugin; load failures print as errors. |
| Plugin data (settings, logs) | `%APPDATA%\Godot\app_userdata\CS2 Map Proto\plugins\<id>\` |
| Built plugins | `plugins\<Name>\` in the project folder (build output; not committed). |
