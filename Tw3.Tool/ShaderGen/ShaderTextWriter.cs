using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Tw3.Archive;
using Tw3.CR2W;

// ShaderTextWriter: the .shader skeleton (properties, features, pixel stage per GBuffer/forward permutation) around the emitted expressions.
internal sealed class GraphFlags { public bool TwoSided, Masked; }

internal static class ShaderTextWriter
{
	internal static readonly ConcurrentDictionary<string, GraphFlags> genFlagCache = new( StringComparer.OrdinalIgnoreCase );

	internal static BundleIndex? genIndex = null;

	internal static GraphFlags GenGraphFlags( string graph ) => GenGraphFlags( genIndex, graph );

	internal static GraphFlags GenGraphFlags( BundleIndex? index, string graph )
	{
		if ( genFlagCache.TryGetValue( graph, out var f ) ) return f;
		f = new GraphFlags();
		try
		{
			if ( index is not null )
			{
				var file = Tw3.CR2W.Cr2wFile.Parse( index.Read( graph.Replace( '\\', '/' ) ) );
				var chunk = file.Chunks.FirstOrDefault( c => c.TypeName == "CMaterialGraph" );
				if ( chunk is not null )
				{
					var tree = Tw3.CR2W.Cr2wReader.ReadChunk( file, chunk, out _ );
					f.TwoSided = tree.Get( "isTwoSided" ) is Tw3.CR2W.Cr2wScalar { Integer: not 0 };
					f.Masked = tree.Get( "isMasked" ) is Tw3.CR2W.Cr2wScalar { Integer: not 0 };
				}
			}
		}
		catch { }
		return genFlagCache[graph] = f;
	}

	static bool IsUnlitSkyGraph( string graphPath )
	{
		var p = graphPath.Replace( '\\', '/' ).ToLowerInvariant();
		return p.Contains( "sky_layered" )
			|| p.Contains( "cloud_layer_" )
			|| p.EndsWith( "/sun.w2mg" )
			|| p.EndsWith( "/moonmat.w2mg" )
			|| p.Contains( "/skyboxes/" );
	}

	internal static string? GenEmitSource( ShaderModel m, BundleIndex? index, GenResult res, out HlslEmitter? emitterOut, out List<string> featuresOut, out List<int> keptIdxOut, out List<int> maskIdxOut )
	{
		emitterOut = null;
		featuresOut = new List<string>();
		keptIdxOut = new List<int>();
		maskIdxOut = new List<int>();

		uint fam = m.Tag & 0xF;
		var tg = m.Targets.Where( t => t.Name.StartsWith( "SV_Target" ) ).ToList();
		var t0 = tg.FirstOrDefault( t => t.Name == "SV_Target0" );
		var t1 = tg.FirstOrDefault( t => t.Name == "SV_Target1" );
		var t2 = tg.FirstOrDefault( t => t.Name == "SV_Target2" );
		if ( t0 is null ) { res.Status = "failed"; res.Error = "pixel shader writes no SV_Target0 (depth / shadow permutation)"; return null; }
		bool gbuf = fam == 5 && t1 is not null && tg.Count >= 3 && t0.W[0] is not null && t1.W[0] is not null && t1.W[3] is not null;
		// Skin, hair, and eye graphs (pbr_skin, pbr_hair, pbr_hair_moving, pbr_eye) are forward-lit in REDengine:
		// their 0x25 GBuffer pass only writes best-fit world normal to SV_Target0, (0, 0, 0, materialId) to SV_Target1, and velocity to SV_Target2.
		static bool IsZeroConst( ExprNode? n ) => n is not null && n.K == "c" && n.V == 0.0;
		bool normalOnlyGbuf = gbuf && IsZeroConst( t1!.W[0] ) && IsZeroConst( t1.W[1] ) && IsZeroConst( t1.W[2] );
		bool hasSpecF0 = gbuf && !normalOnlyGbuf && t2 is not null && t2.W[0] is not null && t2.W[1] is not null && t2.W[2] is not null;
		bool hasTranslucency = gbuf && !normalOnlyGbuf && t0.W[3] is not null;
		bool unlitSky = !gbuf && IsUnlitSkyGraph( m.Graph );
		bool isSkyBox = unlitSky && m.Graph.Replace( '\\', '/' ).Contains( "sky_layered", StringComparison.OrdinalIgnoreCase );
		bool additive = m.Mode == "RBM_Addtive";
		bool blend = m.Mode == "RBM_AlphaBlend" || additive;
		if ( !gbuf && fam != 1 ) { res.Status = "failed"; res.Error = $"tag 0x{m.Tag:X}: neither a GBuffer (low nibble 5, three targets) nor a forward (low nibble 1) permutation"; return null; }
		if ( !gbuf && ( t0.W[0] is null || t0.W[1] is null || t0.W[2] is null || t0.W[3] is null ) ) { res.Status = "failed"; res.Error = "forward target 0 does not write all four components"; return null; }

		var em = new HlslEmitter( m );
		var features = new List<string>();
		var sb = new StringBuilder();   // MainPs assignments
		bool colourFallback = false;
		bool alphaFallback = false;

		// discards that depend on the LOD dither, clip sphere or other non-material data are dropped (docs section 7); the rest is the alpha test
		var keptIdx = GenFilterDiscards( m );
		var keptDiscards = keptIdx.Select( i => m.Discards[i] ).ToList();
		if ( m.Discards.Count - keptDiscards.Count > 0 ) res.Notes.Add( $"{m.Discards.Count - keptDiscards.Count} discard(s) dropped (LOD dither / clip sphere / unmapped inputs)" );
		var maskIdx = m.Mask is null ? new List<int>() : GenFilterDiscards( m.Mask );
		var maskKept = maskIdx.Select( i => m.Mask!.Discards[i] ).ToList();
		if ( m.Mask is not null )
		{
			if ( m.Mask.Discards.Count - maskKept.Count > 0 ) res.Notes.Add( $"masked pass (0x4023): {m.Mask.Discards.Count - maskKept.Count} discard(s) dropped (LOD dither / clip sphere / unmapped inputs)" );
			res.Notes.Add( maskKept.Count > 0
				? $"masked pass (0x4023): {maskKept.Count} material alpha-test discard(s) folded behind F_ALPHA_TEST"
				: "masked pass (0x4023): no material alpha-test discard (LOD dither / clip sphere only): no fold" );
		}

		var roots = new List<ExprNode>();
		List<ExprNode> rgb = new(), strict = new();
		if ( gbuf )
		{
			if ( normalOnlyGbuf )
			{
				for ( int k = 0; k < 3; k++ ) roots.Add( t0.W[k]! );
				if ( t0.W[3] is not null ) { roots.Add( t0.W[3]! ); strict.Add( t0.W[3]! ); }
			}
			else
			{
				for ( int k = 0; k < 3; k++ ) { roots.Add( t0.W[k]! ); strict.Add( t0.W[k]! ); }
				if ( hasTranslucency ) { roots.Add( t0.W[3]! ); strict.Add( t0.W[3]! ); }
				for ( int k = 0; k < 3; k++ ) roots.Add( t1!.W[k]! );
				roots.Add( t1!.W[3]! ); strict.Add( t1.W[3]! );
				if ( hasSpecF0 )
					for ( int k = 0; k < 3; k++ ) { roots.Add( t2!.W[k]! ); strict.Add( t2.W[k]! ); }
			}
		}
		else
		{
			rgb = new List<ExprNode> { t0.W[0]!, t0.W[1]!, t0.W[2]! };
			colourFallback = !additive && !unlitSky && HlslEmitter.HasOpaque( rgb, m.Ps );
			alphaFallback = !additive && !unlitSky && HlslEmitter.HasOpaque( new[] { t0.W[3]! }, m.Ps );
			if ( !colourFallback ) { roots.AddRange( rgb ); strict.AddRange( rgb ); }
			if ( !alphaFallback ) { roots.Add( t0.W[3]! ); strict.Add( t0.W[3]! ); }
		}
		roots.AddRange( keptDiscards ); strict.AddRange( keptDiscards );
		em.Strict = Walk( strict ).ToHashSet();
		em.Plan( roots );

		// the masked pass (0x4023) discards are traced against its own pixel / vertex shaders and emitted by their own emitter (separate temporaries, merged by input name)
		HlslEmitter? mem = null;
		if ( maskKept.Count > 0 )
		{
			mem = new HlslEmitter( m.Mask!, "M" ) { Strict = Walk( maskKept ).ToHashSet() };
			mem.Plan( maskKept );
			foreach ( var kv in mem.TexDecls ) em.TexDecls[kv.Key] = kv.Value;
			foreach ( var kv in mem.InputDecls ) em.InputDecls[kv.Key] = kv.Value;
			em.Need.UnionWith( mem.Need );
			em.InterpsUsed.UnionWith( mem.InterpsUsed );
			em.UsesSceneZ |= mem.UsesSceneZ;
		}

		string E( ExprNode n ) => em.Text( n );
		var guarded = new StringBuilder();
		var clipColour = new StringBuilder();
		var clipMask = new StringBuilder();
		if ( keptDiscards.Count > 0 || maskKept.Count > 0 ) features.Add( "F_ALPHA_TEST" );
		if ( keptDiscards.Count > 0 )
		{
			clipColour.Append( "\t\t#if ( S_ALPHA_TEST )\n" );
			foreach ( var d in keptDiscards ) clipColour.Append( $"\t\t\tclip( {E( d )} ? -1.0 : 1.0 );\n" );
			clipColour.Append( "\t\t#endif\n" );
		}
		if ( mem is not null )
		{
			clipMask.Append( "\t\t#if ( S_ALPHA_TEST )\n" );
			foreach ( var d in maskKept ) clipMask.Append( $"\t\t\tclip( {mem.Text( d )} ? -1.0 : 1.0 );\n" );
			clipMask.Append( "\t\t#endif\n" );
		}

		if ( normalOnlyGbuf )
		{
			var diffuse = m.Nm.TexNames.Values.FirstOrDefault( v => v.Equals( "Diffuse", StringComparison.OrdinalIgnoreCase ) )
				?? m.Params.Keys.FirstOrDefault( k => m.Params[k].Kind == 't' && k.Equals( "Diffuse", StringComparison.OrdinalIgnoreCase ) )
				?? m.Nm.TexNames.Values.FirstOrDefault( v => v.Contains( "diffuse", StringComparison.OrdinalIgnoreCase ) || v.Contains( "color", StringComparison.OrdinalIgnoreCase ) )
				?? m.Params.Keys.FirstOrDefault( k => m.Params[k].Kind == 't' && ( k.Contains( "diffuse", StringComparison.OrdinalIgnoreCase ) || k.Contains( "color", StringComparison.OrdinalIgnoreCase ) ) );
			string albedoExpr = "float3( 0.5, 0.5, 0.5 )";
			if ( diffuse is not null )
			{
				var san = GenSanitize( diffuse );
				albedoExpr = $"Tex2DS( g_t_{san}, g_sSampler0, i.vTextureCoords.xy ).rgb";
				if ( !em.TexDecls.ContainsKey( "g_t_" + san ) )
					em.TexDecls["g_t_" + san] = $"CreateInputTexture2D( Tw3_{san}, Linear, 8, \"None\", \"_color\", \",0/,0/0\", Default4( 0.50, 0.50, 0.50, 1.00 ) );\n\tTexture2D g_t_{san} < Channel( RGBA, Box( Tw3_{san} ), Linear ); OutputFormat( DXT5 ); SrgbRead( false ); >;";
			}
			res.Notes.Add( "normal-only GBuffer pass (skin/hair/eye): RT1.xyz is (0,0,0) and RT0.xyz is the best-fit world normal -> m.Normal; Albedo sampled from '" + ( diffuse ?? "none (grey 0.5)" ) + "' (pow 2.2); Roughness from RT0.w (fallback 0.5)" );
			sb.Append( $"\t\tfloat3 vAlbedoGamma = {albedoExpr};\n" );
			sb.Append( "\t\t// RT0.xyz is best-fit encoded ( 0.5 * n / max|n| * LUT + 0.5 ): the LUT only scales the vector, the direction is what matters\n" );
			sb.Append( $"\t\tfloat3 vNormalRed = float3( {E( t0.W[0]! )}, {E( t0.W[1]! )}, {E( t0.W[2]! )} ) * 2.0 - 1.0;\n" );
			sb.Append( $"\t\tfloat flRoughness = {( t0.W[3] is not null ? E( t0.W[3]! ) : "0.5" )};\n" );
			sb.Append( "\t\tfloat3 vNormalWsOut = Tw3FromRed( vNormalRed );\n" );
			guarded.Append( "\t\tm.Albedo = pow( saturate( vAlbedoGamma ), 2.2 );\n" );
			guarded.Append( "\t\tm.Normal = vNormalWsOut / max( length( vNormalWsOut ), 0.00001 );\n" );
			guarded.Append( "\t\tm.TextureCoords = i.vTextureCoords.xy;\n" );
			guarded.Append( "\t\tm.Roughness = saturate( flRoughness );\n" );
			guarded.Append( "\t\tm.Metalness = 0;\n\t\tm.AmbientOcclusion = 1;\n\t\tm.TintMask = 1;\n\t\tm.Opacity = 1;\n\t\tm.Emission = 0;\n\t\tm.Transmission = 0;\n" );
		}
		else if ( gbuf )
		{
			res.Notes.Add( "GBuffer pass: RT0.rgb -> Albedo (pow 2.2); RT0.w -> m.Transmission; RT1.xyz -> m.Normal (the traced expression already applies the tangent frame, so it is a world normal in the RED frame, taken back to the engine axes); RT1.w -> m.Roughness = saturate( RT1.w ); RT2.rgb -> Specular F0 (pow 2.2) deriving m.Metalness & metallic Albedo; RT3 velocity ignored" );
			sb.Append( $"\t\tfloat3 vAlbedoGamma = float3( {E( t0.W[0]! )}, {E( t0.W[1]! )}, {E( t0.W[2]! )} );\n" );
			if ( hasTranslucency )
				sb.Append( $"\t\tfloat flTranslucency = {E( t0.W[3]! )};\n" );
			sb.Append( $"\t\t// RT1.xyz is best-fit encoded ( 0.5 * n / max|n| * LUT + 0.5 ): the LUT only scales the vector, the direction is what matters\n" );
			sb.Append( $"\t\tfloat3 vNormalRed = float3( {E( t1!.W[0]! )}, {E( t1.W[1]! )}, {E( t1.W[2]! )} ) * 2.0 - 1.0;\n" );
			sb.Append( $"\t\tfloat flRoughness = {E( t1.W[3]! )};\n" );
			if ( hasSpecF0 )
				sb.Append( $"\t\tfloat3 vSpecF0Gamma = float3( {E( t2!.W[0]! )}, {E( t2.W[1]! )}, {E( t2.W[2]! )} );\n" );
			sb.Append( "\t\tfloat3 vNormalWsOut = Tw3FromRed( vNormalRed );\n" );
			guarded.Append( "\t\tm.Albedo = pow( saturate( vAlbedoGamma ), 2.2 );\n" );
			if ( hasSpecF0 )
			{
				guarded.Append( "\t\tfloat3 vSpecF0 = pow( saturate( vSpecF0Gamma ), 2.2 );\n" );
				guarded.Append( "\t\tfloat flMaxF0 = max( vSpecF0.r, max( vSpecF0.g, vSpecF0.b ) );\n" );
				guarded.Append( "\t\tm.Metalness = smoothstep( 0.06, 0.25, flMaxF0 );\n" );
				guarded.Append( "\t\tm.Albedo = lerp( m.Albedo, vSpecF0, m.Metalness );\n" );
			}
			else
			{
				guarded.Append( "\t\tm.Metalness = 0;\n" );
			}
			guarded.Append( "\t\tm.Normal = vNormalWsOut / max( length( vNormalWsOut ), 0.00001 );\n" );
			guarded.Append( "\t\tm.TextureCoords = i.vTextureCoords.xy;\n" );
			guarded.Append( "\t\tm.Roughness = saturate( flRoughness );\n" );
			bool isPbrStd = m.Graph.Replace( '\\', '/' ).EndsWith( "engine/materials/graphs/pbr_std.w2mg", StringComparison.OrdinalIgnoreCase );
			if ( isPbrStd )
			{
				em.InputDecls["g_fl_VertexAoStrength"] = "float g_fl_VertexAoStrength < Default( 0.0 ); Range( 0, 1 ); UiGroup( \"Material\" ); >;";
				guarded.Append( "\t\tm.AmbientOcclusion = lerp( 1.0, i.vVertexColor.r, saturate( g_fl_VertexAoStrength ) );\n" );
			}
			else
			{
				guarded.Append( "\t\tm.AmbientOcclusion = 1;\n" );
			}
			guarded.Append( "\t\tm.TintMask = 1;\n\t\tm.Opacity = 1;\n\t\tm.Emission = 0;\n" );
			guarded.Append( hasTranslucency ? "\t\tm.Transmission = saturate( flTranslucency );\n" : "\t\tm.Transmission = 0;\n" );
		}
		else
		{
			if ( blend ) { features.Add( "F_TRANSLUCENT" ); if ( additive ) features.Add( "F_ADDITIVE_BLEND" ); }
			if ( !alphaFallback )
			{
				sb.Append( $"\t\tfloat flAlphaOut = {E( t0.W[3]! )};\n" );
			}
			else
			{
				var diffuseAlpha = m.Nm.TexNames.Values.FirstOrDefault( v => v.Equals( "Diffuse", StringComparison.OrdinalIgnoreCase ) )
					?? m.Nm.TexNames.Values.FirstOrDefault( v => v.Contains( "diffuse", StringComparison.OrdinalIgnoreCase ) || v.Contains( "color", StringComparison.OrdinalIgnoreCase ) );
				var opacityParam = m.Nm.RowNames.Values.FirstOrDefault( v => v.Equals( "Opacity", StringComparison.OrdinalIgnoreCase ) )
					?? m.Params.Keys.FirstOrDefault( k => m.Params[k].Kind == 's' && k.Equals( "Opacity", StringComparison.OrdinalIgnoreCase ) );
				string alphaExpr = "1.0";
				if ( diffuseAlpha is not null )
				{
					var san = GenSanitize( diffuseAlpha );
					if ( !em.TexDecls.ContainsKey( "g_t_" + san ) )
						em.TexDecls["g_t_" + san] = $"CreateInputTexture2D( Tw3_{san}, Linear, 8, \"None\", \"_color\", \",0/,0/0\", Default4( 0.50, 0.50, 0.50, 1.00 ) );\n\tTexture2D g_t_{san} < Channel( RGBA, Box( Tw3_{san} ), Linear ); OutputFormat( DXT5 ); SrgbRead( false ); >;";
					alphaExpr = $"Tex2DS( g_t_{san}, g_sSampler0, i.vTextureCoords.xy ).a";
				}
				if ( opacityParam is not null )
				{
					var opSan = "g_fl_" + GenSanitize( opacityParam );
					if ( !em.InputDecls.ContainsKey( opSan ) )
					{
						var def = m.Params.TryGetValue( opacityParam, out var gp ) && gp.Default.Length > 0 ? gp.Default[0] : 1.0;
						em.InputDecls[opSan] = $"float {opSan} < Default( {GenNum( def, 'f' )} ); Range( -1000, 1000 ); UiGroup( \"Material\" ); >;";
					}
					alphaExpr = diffuseAlpha is not null ? $"min( {alphaExpr}, {opSan} )" : opSan;
				}
				if ( !em.InputDecls.ContainsKey( "g_vFxTint" ) )
					em.InputDecls["g_vFxTint"] = "float4 g_vFxTint < Default4( 1, 1, 1, 1 ); UiGroup( \"Tw3 globals\" ); >;   // cb2[2]: per-draw FX colour and opacity";
				var alphaDesc = diffuseAlpha is null
					? ( opacityParam is null ? "1.0" : $"'{opacityParam}'" )
					: ( opacityParam is null ? $"'{diffuseAlpha}'.a" : $"min( '{diffuseAlpha}'.a, '{opacityParam}' )" );
				em.Approx.Add( $"alpha expression depends on lighting terms the tracer cannot resolve (loops / dynamic constant buffers): replaced by {alphaDesc} * g_vFxTint.w" );
				sb.Append( $"\t\tfloat flAlphaOut = saturate( {alphaExpr} * g_vFxTint.w );\n" );
			}
			if ( additive )
			{
				sb.Append( $"\t\tfloat3 vColourOut = float3( {E( t0.W[0]! )}, {E( t0.W[1]! )}, {E( t0.W[2]! )} );\n" );
				res.Notes.Add( "forward additive: colour expression (it already contains cb2[2].xyz = g_vFxTint) -> m.Emission; Albedo 0; Opacity 1 (S_ADDITIVE_BLEND adds the colour)" );
			}
			else if ( !colourFallback )
			{
				sb.Append( $"\t\tfloat3 vColourOut = float3( {E( t0.W[0]! )}, {E( t0.W[1]! )}, {E( t0.W[2]! )} );\n" );
				res.Notes.Add( "forward: colour expression -> m.Albedo directly (it is the shader's linear output colour; ASSUMED, no gamma conversion)" );
			}
			else
			{
				var diffuse = m.Nm.TexNames.Values.FirstOrDefault( v => v.Equals( "Diffuse", StringComparison.OrdinalIgnoreCase ) ) ?? m.Nm.TexNames.Values.FirstOrDefault( v => v.Contains( "diffuse", StringComparison.OrdinalIgnoreCase ) || v.Contains( "color", StringComparison.OrdinalIgnoreCase ) );
				string fall = "float3( 0.5, 0.5, 0.5 )";
				if ( diffuse is not null )
				{
					var san = GenSanitize( diffuse );
					fall = $"Tex2DS( g_t_{san}, g_sSampler0, i.vTextureCoords.xy ).rgb";
					var nrm = diffuse.Contains( "normal", StringComparison.OrdinalIgnoreCase );
					em.TexDecls["g_t_" + san] = $"CreateInputTexture2D( Tw3_{san}, Linear, 8, \"None\", \"_color\", \",0/,0/0\", Default4( 0.50, 0.50, 0.50, 1.00 ) );\n\tTexture2D g_t_{san} < Channel( RGBA, Box( Tw3_{san} ), Linear ); OutputFormat( DXT5 ); SrgbRead( false ); >;";
					fall = "pow( saturate( " + fall + " ), 2.2 )";
				}
				em.Approx.Add( "colour expression depends on lighting terms the tracer cannot resolve (loops / dynamic constant buffers): replaced by " + ( diffuse is null ? "grey 0.5" : "the raw '" + diffuse + "' texture rgb, pow 2.2" ) );
				sb.Append( $"\t\tfloat3 vColourOut = {fall};\n" );
			}
			if ( unlitSky )
			{
				guarded.Append( "\t\treturn float4( max( vColourOut, 0.0 ), saturate( flAlphaOut ) );\n" );
				res.Notes.Add( "unlit sky/cloud forward pass: returns traced float4( vColourOut, flAlphaOut ) directly without ShadingModelStandard::Shade; DepthWriteEnable = false, CullMode = NONE" );
			}
			else
			{
				if ( additive )
				{
					guarded.Append( "\t\tm.Albedo = 0;\n\t\tm.Emission = vColourOut;\n\t\tm.Opacity = 1;\n" );
				}
				else
				{
					guarded.Append( "\t\tm.Albedo = " + ( colourFallback ? "vColourOut" : "saturate( vColourOut )" ) + ";\n\t\tm.Emission = 0;\n" );
					guarded.Append( "\t\t#if ( S_TRANSLUCENT )\n\t\t\tm.Opacity = saturate( flAlphaOut );\n\t\t#else\n\t\t\tm.Opacity = 1;\n\t\t#endif\n" );
				}
				guarded.Append( "\t\tm.Normal = normalize( i.vNormalWs );\n\t\tm.TextureCoords = i.vTextureCoords.xy;\n\t\tm.Roughness = 1;\n\t\tm.Metalness = 0;\n\t\tm.AmbientOcclusion = 1;\n\t\tm.TintMask = 1;\n\t\tm.Transmission = 0;\n" );
				res.Notes.Add( "forward pass: the game shader lights the surface itself; only colour and alpha are reproduced, s&box lights the result (Roughness 1, flat vertex normal)" );
			}
		}
		if ( m.Nm.TexNames.Count == 0 && em.TexDecls.Count == 0 ) { }

		// graph flags
		var flags = GenGraphFlags( index, m.Graph );
		if ( flags.TwoSided ) features.Add( "F_RENDER_BACKFACES" );

		// prologue
		var pro = new StringBuilder();
		if ( em.Need.Contains( "worldpos" ) ) pro.Append( "\t\tfloat3 vWorldPosM = Tw3ToRed( i.vPositionWithOffsetWs.xyz + g_vCameraPositionWs ) * 0.0254;\n" );
		if ( em.Need.Contains( "camera" ) ) pro.Append( "\t\tfloat3 vCamRed = Tw3ToRed( g_vCameraPositionWs ) * 0.0254;\n" );
		if ( em.Need.Contains( "normal" ) ) pro.Append( "\t\tfloat3 vNormalIn = Tw3ToRed( i.vNormalWs );\n" );
		if ( em.Need.Contains( "tangent" ) ) pro.Append( "\t\tfloat3 vTangentRed = Tw3ToRed( i.vTangentUWs );\n" );
		if ( em.Need.Contains( "bitangent" ) ) pro.Append( "\t\tfloat3 vBitangentRed = Tw3ToRed( i.vTangentVWs );\n" );
		if ( em.Need.Contains( "viewz" ) ) pro.Append( "\t\tfloat flViewZ = Depth::Linearize( Depth::Normalize( i.vPositionSs.z ), i.vPositionSs.xy ) * 0.0254;\n" );
		if ( em.Need.Contains( "frontface" ) ) pro.Append( "\t\tbool bIsFrontFace = true;\n\t\t#if ( S_RENDER_BACKFACES )\n\t\t\tbIsFrontFace = i.face;\n\t\t#endif\n" );
		if ( em.UsesSceneZ ) pro.Append( "\t\tfloat flSceneZ = Depth::GetLinear( i.vPositionSs.xy ) * 0.0254;\n" );
		foreach ( var reg in em.TexDimRegs )
		{
			if ( m.HasDs && reg == 5 )
				pro.Append( "\t\tuint uDimW_t5, uDimH_t5;\n\t\tg_tControl.GetDimensions( uDimW_t5, uDimH_t5 );\n" );
			else if ( m.Nm.TexNames.TryGetValue( reg, out var tn ) )
				pro.Append( $"\t\tuint uDimW_t{reg}, uDimH_t{reg};\n\t\tg_t_{GenSanitize( tn )}.GetDimensions( uDimW_t{reg}, uDimH_t{reg} );\n" );
		}

		string baseName = GenBaseName( m.Graph, m.Tag );
		var shader = new StringBuilder();
		shader.Append( "// Generated by Tw3.Tool shader-gen from the game's compiled shaders (graph " + m.Graph.Replace( '\\', '/' ) + ", tag 0x" + m.Tag.ToString( "X" ) + ", pixel shader " + Hex( m.PsKey ) + ").\n" );
		shader.Append( "// Features to set on the material: " + ( features.Count == 0 ? "none" : string.Join( ", ", features ) ) + ". Do not edit by hand; see docs/SHADERGEN.md.\n" );
		shader.Append( "HEADER\n{\n\tDescription = \"Generated from " + m.Graph.Replace( '\\', '/' ) + " tag 0x" + m.Tag.ToString( "X" ) + "\";\n}\n\n" );
		shader.Append( "FEATURES\n{\n\t#include \"common/features.hlsl\"\n\n\tFeature( F_ALPHA_TEST, 0..1, \"Alpha test\" );\n\tFeature( F_TRANSLUCENT, 0..1, \"Alpha blend (F_ADDITIVE_BLEND makes it additive)\" );\n}\n\n" );
		shader.Append( "MODES\n{\n\tForward();\n\tDepth();\n}\n\n" );
		shader.Append( "COMMON\n{\n\t#include \"common/shared.hlsl\"\n}\n\n" );
		shader.Append( "struct VertexInput\n{\n\t#include \"common/vertexinput.hlsl\"\n};\n\n" );
		shader.Append( "struct PixelInput\n{\n\t#include \"common/pixelinput.hlsl\"\n};\n\n" );
		if ( isSkyBox )
		{
			shader.Append( "VS\n{\n\t#include \"common/vertex.hlsl\"\n\n\tPixelInput MainVs( VertexInput v )\n\t{\n\t\tPixelInput i = ProcessVertex( v );\n\t\tfloat flSkyboxScale = g_flNearPlane + g_flFarPlane;\n\t\tfloat3 vPositionWs = g_vCameraPositionWs.xyz + v.vPositionOs.xyz * flSkyboxScale;\n\t\ti.vPositionPs = Position3WsToPs( vPositionWs );\n\t\ti.vPositionWs = vPositionWs;\n\t\treturn FinalizeVertex( i );\n\t}\n}\n\n" );
		}
		else
		{
			shader.Append( "VS\n{\n\t#include \"common/vertex.hlsl\"\n\n\tPixelInput MainVs( VertexInput v )\n\t{\n\t\tPixelInput i = ProcessVertex( v );\n\t\treturn FinalizeVertex( i );\n\t}\n}\n\n" );
		}
		shader.Append( "PS\n{\n" );
		bool hasAlphaTest = keptDiscards.Count > 0 || maskKept.Count > 0;
		bool hasTranslucent = !gbuf && !isSkyBox;
		bool hasAdditive = !gbuf && !unlitSky && additive;
		bool hasBackfaces = ( !unlitSky && ( flags.TwoSided || gbuf ) ) || em.Need.Contains( "frontface" );
		if ( hasAlphaTest ) shader.Append( "\tStaticCombo( S_ALPHA_TEST, F_ALPHA_TEST, Sys( ALL ) );\n" );
		if ( hasTranslucent ) shader.Append( "\tStaticCombo( S_TRANSLUCENT, F_TRANSLUCENT, Sys( ALL ) );\n" );
		if ( hasAdditive ) shader.Append( "\tStaticCombo( S_ADDITIVE_BLEND, F_ADDITIVE_BLEND, Sys( ALL ) );\n" );
		if ( hasBackfaces ) shader.Append( "\tStaticCombo( S_RENDER_BACKFACES, F_RENDER_BACKFACES, Sys( ALL ) );\n" );
		shader.Append( "\n\t#include \"common/pixel.hlsl\"\n\n" );
		if ( isSkyBox )
		{
			shader.Append( "\tRenderState( DepthWriteEnable, false );\n" );
			shader.Append( "\tRenderState( DepthEnable, true );\n" );
			shader.Append( "\tRenderState( DepthFunc, GREATER_EQUAL );\n" );
			shader.Append( "\tRenderState( CullMode, NONE );\n" );
			shader.Append( "\tBoolAttribute( sky, true );\n\n" );
		}
		else if ( unlitSky )
		{
			shader.Append( "\tRenderState( DepthWriteEnable, false );\n" );
			shader.Append( "\tRenderState( CullMode, NONE );\n\n" );
		}
		shader.Append( "\tSamplerState g_sSampler0 < Filter( Anisotropic ); AddressU( WRAP ); AddressV( WRAP ); >;\n" );
		shader.Append( "\t// Textures are sampled RAW (no sRGB decode): the game does its colour maths on the gamma value (docs/SHADER_FORMULAS.md section 1.4).\n" );
		foreach ( var d in em.TexDecls.Values ) shader.Append( '\t' ).Append( d ).Append( '\n' );
		shader.Append( '\n' );
		foreach ( var d in em.InputDecls.Values ) shader.Append( '\t' ).Append( d ).Append( '\n' );
		if ( em.ConstArrayDecls.Count > 0 )
		{
			shader.Append( '\n' );
			foreach ( var d in em.ConstArrayDecls.Values ) shader.Append( '\t' ).Append( d ).Append( '\n' );
		}
		if ( em.HelperDecls.Count > 0 )
		{
			shader.Append( '\n' );
			foreach ( var d in em.HelperDecls.Values ) shader.Append( d ).Append( '\n' );
		}
		shader.Append( "\n\t// The mount maps RED world axes (x, y, z) to engine (y, -x, z) and metres to inches; world-space vectors are converted back so the game's maths runs unchanged.\n" );
		shader.Append( "\tfloat3 Tw3ToRed( float3 v ) { return float3( -v.y, v.x, v.z ); }\n\tfloat3 Tw3FromRed( float3 v ) { return float3( v.y, -v.x, v.z ); }\n\n" );
		shader.Append( "\tfloat4 MainPs( PixelInput i ) : SV_Target0\n\t{\n" );
		if ( !unlitSky ) shader.Append( "\t\tMaterial m = Material::Init( i );\n" );
		shader.Append( pro );
		if ( mem is not null ) shader.Append( mem.Body );
		shader.Append( clipMask );
		shader.Append( em.Body );
		shader.Append( clipColour );
		shader.Append( sb );
		shader.Append( guarded );
		if ( !unlitSky ) shader.Append( "\n\t\treturn ShadingModelStandard::Shade( i, m );\n" );
		shader.Append( "\t}\n}\n" );

		string text = shader.ToString();

		res.Approximations.AddRange( em.Approx );
		res.Unmapped.AddRange( em.Unmapped );
		if ( mem is not null ) { res.Approximations.AddRange( mem.Approx ); res.Unmapped.AddRange( mem.Unmapped ); }
		res.OpsSeen.UnionWith( em.OpsSeen );
		if ( mem is not null ) res.OpsSeen.UnionWith( mem.OpsSeen );
		res.Notes.Add( "ops: " + string.Join( " ", res.OpsSeen ) );
		if ( !gbuf )
		{
			res.AlphaExact = !alphaFallback && !GenLeavesApproximate( m, new[] { t0.W[3]! } );
			res.ColourExact = ( additive || !colourFallback ) && !GenLeavesApproximate( m, new[] { t0.W[0]!, t0.W[1]!, t0.W[2]! } );
			res.Notes.Add( $"alpha expression exact: {res.AlphaExact}; colour expression exact: {res.ColourExact}" );
		}
		res.Status = em.Approx.Count == 0 && ( mem is null || mem.Approx.Count == 0 ) ? "complete" : "partial";
		emitterOut = em;
		featuresOut = features;
		keptIdxOut = keptIdx;
		maskIdxOut = maskIdx;
		return text;
	}

#if !TW3_MOUNT
	internal static void GenEmit( ShaderModel m, GenResult res, string outDir )
	{
		var text = GenEmitSource( m, genIndex, res, out var em, out var features, out var keptIdx, out var maskIdx );
		if ( text is null || em is null ) return;

		string baseName = GenBaseName( m.Graph, m.Tag );
		Directory.CreateDirectory( outDir );
		res.ShaderPath = Path.Combine( outDir, baseName + ".shader" );
		res.ExprPath = Path.Combine( outDir, baseName + ".expr.json" );
		File.WriteAllText( res.ShaderPath, text );
		GenWriteJson( res.ExprPath, m, res, features, em );
		var colourGate = keptIdx.Select( i => (Idx: i, Ssa: i < m.DiscardIds.Count ? m.DiscardIds[i] : -1) ).ToList();
		var maskGate = m.Mask is null ? new List<(int Idx, int Ssa)>() : maskIdx.Select( i => (Idx: i, Ssa: i < m.Mask.DiscardIds.Count ? m.Mask.DiscardIds[i] : -1) ).ToList();
		res.Check = GenSelfCheck( m, res.ExprPath, colourGate, maskGate, out res.CheckErr );
	}
#endif
}
