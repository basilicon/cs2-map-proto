using System.Collections.Generic;
using Godot;
using Cs2MapProto.Model;

namespace Cs2MapProto.Editor;

/// <summary>Shows the layout's props as their CS2 models (textured, once ModelPreviews has them), plus a ghost of
/// the model the Prop tool would place under the cursor.</summary>
public partial class PropRenderer : Node3D
{
    readonly List<(MeshInstance3D mi, string model)> _instances = new();
    MeshInstance3D _ghost;
    string _ghostModel;

    public override void _Ready()
    {
        _ghost = new MeshInstance3D { Name = "PropGhost", Layers = PreviewRenderer.PreviewLayer, Transparency = 0.45f, Visible = false, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off };
        AddChild(_ghost);
    }

    /// <summary>Hammer-space placement as a Godot transform (the meshes are already in Godot axes).</summary>
    public static Transform3D TransformOf(Vec3 position, float yaw, float scale) =>
        new(new Basis(Vector3.Up, Mathf.DegToRad(yaw)).Scaled(Vector3.One * (scale > 0 ? scale : 1f)), Space.ToGodot(position));

    /// <summary>Matches the instances to the document's props (cheap: models load once and are shared).</summary>
    public void Sync(MapDocument doc)
    {
        while (_instances.Count > doc.Props.Count)
        {
            _instances[^1].mi.QueueFree();
            _instances.RemoveAt(_instances.Count - 1);
        }
        while (_instances.Count < doc.Props.Count)
        {
            var mi = new MeshInstance3D { Layers = PreviewRenderer.PreviewLayer };
            AddChild(mi);
            _instances.Add((mi, null));
        }
        for (int i = 0; i < doc.Props.Count; i++)
        {
            var p = doc.Props[i];
            var (mi, shown) = _instances[i];
            mi.Transform = TransformOf(p.Position, p.Yaw, p.Scale);
            if (shown == p.Model) continue;
            _instances[i] = (mi, p.Model);
            mi.Mesh = null;
            var model = p.Model;
            int index = i;
            ModelPreviews.Instance?.Request(model, v =>
            {
                if (!IsInstanceValid(mi) || index >= _instances.Count || _instances[index].mi != mi || _instances[index].model != model) return;
                ModelPreviews.Instance.Apply(mi, v);
            });
        }
    }

    /// <summary>The Prop tool's preview of what a click would place; model null hides it.</summary>
    public void SetGhost(string model, Vec3 position, float yaw, float scale)
    {
        if (model == null) { _ghost.Visible = false; return; }
        _ghost.Transform = TransformOf(position, yaw, scale);
        _ghost.Visible = true;
        if (model == _ghostModel) return;
        _ghostModel = model;
        _ghost.Mesh = null;
        ModelPreviews.Instance?.Request(model, v => { if (_ghostModel == model) ModelPreviews.Instance.Apply(_ghost, v); });
    }
}
