using System.Collections.Generic;
using Godot;
using Cs2MapProto.Model;

namespace Cs2MapProto.Editor;

/// <summary>Lights the preview like the map will be lit: an omni light per point light, and the scene's sun and
/// ambient light following the Lighting settings. Only an approximation of CS2's baked result (Godot has no
/// lumens, so brightness is scaled to look similar), but colours, directions and reach match.</summary>
public partial class LightRenderer : Node3D
{
    readonly List<OmniLight3D> _omnis = new();

    /// <summary>Godot energy per 1000 lumens, and the sun's energy per light_environment brightness unit. Omni lights fade
    /// over their range only: Godot's inverse-square falloff assumes metres, and would make them vanish at Hammer scale.</summary>
    const float EnergyPerKiloLumen = 0.8f, SunEnergyPerBrightness = 0.55f;
    /// <summary>More shadowed omni lights than this would slow the editor down; the rest light without shadows.</summary>
    const int MaxShadowed = 8;

    public void Sync(MapDocument doc, DirectionalLight3D sun, WorldEnvironment world)
    {
        while (_omnis.Count > doc.Lights.Count) { _omnis[^1].QueueFree(); _omnis.RemoveAt(_omnis.Count - 1); }
        while (_omnis.Count < doc.Lights.Count)
        {
            var o = new OmniLight3D { Layers = PreviewRenderer.PreviewLayer, OmniAttenuation = 0f };
            AddChild(o);
            _omnis.Add(o);
        }
        int shadowed = 0;
        for (int i = 0; i < doc.Lights.Count; i++)
        {
            var l = doc.Lights[i];
            var o = _omnis[i];
            o.Position = Space.ToGodot(l.Position);
            o.LightColor = EditorUi.FromHammerColor(l.Color);
            o.LightEnergy = Mathf.Max(0, l.Brightness) / 1000f * EnergyPerKiloLumen;
            o.OmniRange = Mathf.Max(2, l.Range);
            o.ShadowEnabled = l.CastShadows && shadowed++ < MaxShadowed;
        }

        var lit = doc.Lighting;
        if (sun != null)
        {
            sun.Visible = lit.Sun;
            sun.LightColor = EditorUi.FromHammerColor(lit.SunColor);
            sun.LightEnergy = Mathf.Max(0, lit.SunBrightness) * SunEnergyPerBrightness;
            sun.ShadowEnabled = lit.SunShadows;
            // Hammer pitch / yaw: the direction the light travels. A DirectionalLight3D shines along its -Z.
            float p = Mathf.DegToRad(Mathf.Clamp(lit.SunPitch, -89.5f, 89.5f)), y = Mathf.DegToRad(lit.SunYaw);
            var dir = Space.ToGodot(Mathf.Cos(p) * Mathf.Cos(y), Mathf.Cos(p) * Mathf.Sin(y), -Mathf.Sin(p)).Normalized();
            sun.Basis = Basis.LookingAt(dir, Mathf.Abs(dir.Y) > 0.99f ? Vector3.Forward : Vector3.Up);
        }
        if (world?.Environment is { } env)
        {
            // Without a sun the scene would go black in the editor; keep a little light to edit by.
            env.AmbientLightColor = EditorUi.FromHammerColor(lit.AmbientColor);
            env.AmbientLightEnergy = Mathf.Max(lit.Sun ? 0f : 0.25f, 0.55f * lit.AmbientIntensity);
        }
    }
}
