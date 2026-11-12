// ConstantMap: what the game's frame / per-draw constant-buffer rows ( cbN[row].comp ) mean to the generated shader, as a data table.
// Rows of the material buffer (cb4) are named per graph (see GraphParameters), not listed here. Any row not in the table becomes an unmapped
// input g_vTw3_cb<N>_<row> (float4) with the default from UnmappedDefaults. Sources: docs/SHADERGEN.md section 4, docs/SHADER_FORMULAS.md section 3.4.

/// <summary>One mapped constant row (or some of its components). Expr uses {c} for the component letter; Decl is the s&amp;box input declaration (null for built-ins).</summary>
internal sealed record GlobalConstant( int Cls, int Row, string Comps, string? DeclName, string? Decl, string Expr, string Need = "" );

internal static class ConstantMap
{
	public static readonly GlobalConstant[] Mapped =
	{
		new( 2, 0, "xyzw", "g_vFxParams", "float4 g_vFxParams < Default4( 0, 1, 0, 0 ); UiGroup( \"Tw3 globals\" ); >;   // cb2[0] (wetness / fade amount; .y is a divisor, so the default is ( 0, 1, 0, 0 ), docs/SHADER_CONSTANTS.md)", "g_vFxParams.{c}" ),
		new( 2, 2, "xyzw", "g_vFxTint", "float4 g_vFxTint < Default4( 1, 1, 1, 1 ); UiGroup( \"Tw3 globals\" ); >;   // cb2[2]: per-draw FX colour and opacity", "g_vFxTint.{c}" ),
		new( 0, 9, "w", "g_flDayNight", "float g_flDayNight < Default( 1 ); Range( 0, 1 ); UiGroup( \"Tw3 globals\" ); >;   // cb0[9].w: 0 night, 1 day (inferred)", "g_flDayNight" ),
		new( 0, 9, "xyz", "g_vTw3_LightDir", "float3 g_vTw3_LightDir < Default3( 0, 0, 1 ); UiGroup( \"Tw3 globals\" ); >;   // cb0[9].xyz: main directional light direction (sun), sign towards the light ASSUMED; set by the mount", "g_vTw3_LightDir.{c}", Need: "lightdir" ),
		new( 0, 0, "x", null, null, "g_flTime" ),
		new( 0, 1, "z", null, null, "g_vInvViewportSize.x" ),
		new( 0, 1, "w", null, null, "g_vInvViewportSize.y" ),
		new( 1, 36, "xyz", null, null, "vCamRed.{c}", Need: "camera" ),
	};

	/// <summary>Assumed defaults of unmapped cb2 rows: the colour-shift palette matrices are identity for an unmodified mesh (docs/SHADER_FORMULAS.md 3.4). Everything else defaults to 0.</summary>
	public static readonly Dictionary<(int Cls, int Row), string> UnmappedDefaults = new()
	{
		[(2, 7)] = "1, 0, 0, 0", [(2, 8)] = "0, 1, 0, 0", [(2, 9)] = "0, 0, 1, 0",
		[(2, 11)] = "0, 0, 1, 0", [(2, 12)] = "0, 1, 0, 0", [(2, 13)] = "1, 0, 0, 0",
	};

	public const string ZeroDefault = "0, 0, 0, 0";

	/// <summary>The table entry for a constant component, or null when the row is unmapped.</summary>
	public static GlobalConstant? Find( int cls, int row, char comp ) => Mapped.FirstOrDefault( g => g.Cls == cls && g.Row == row && g.Comps.Contains( comp ) );

	public static bool IsKnown( int cls, int row, int comp ) => Find( cls, row, "xyzw"[comp] ) is not null;
}
