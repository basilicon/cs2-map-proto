shader_type spatial;
render_mode cull_back;

// CS2 props: the model's own texture coordinates on its material's colour texture (or a flat colour while it
// loads / when it has none).
uniform vec3 base_color : source_color = vec3(0.7);
uniform bool use_texture = false;
uniform sampler2D albedo_texture : source_color, filter_linear_mipmap, repeat_enable;
// Props whose origin (Hammer Z) is at or above this aren't drawn (top view of a lower level).
uniform float hide_above = 1e9;

void fragment() {
	if (NODE_POSITION_WORLD.y >= hide_above) discard;
	ALBEDO = use_texture ? texture(albedo_texture, UV).rgb : base_color;
	ROUGHNESS = 0.9;
}
