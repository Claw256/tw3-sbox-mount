using Tw3.Archive;
using Tw3.CR2W;
using Tw3.Formats;

namespace Sandbox.Mounting.Witcher3;

/// <summary>
/// Builds a static <c>.w2mesh</c> into an engine Model: the lowest LOD present in the file (LOD0 for nearly all), one engine mesh per render chunk,
/// materials from the mesh's own CMaterialInstance chunks or the imported .w2mi.
/// </summary>
class MeshLoader( BundleEntry file ) : ResourceLoader<Witcher3Mount>
{
	/// <summary>REDengine is Z-up, X right, Y forward, in metres; the engine is Z-up, X forward, Y left, in inches. A rotation about Z, so winding is unchanged.</summary>
	const float MetresToInches = 39.3700787f;

	static Vector3 Convert( System.Numerics.Vector3 v ) => new Vector3( v.Y, -v.X, v.Z ) * MetresToInches;
	static Vector3 ConvertDirection( System.Numerics.Vector3 v ) => new Vector3( v.Y, -v.X, v.Z );

	/// <summary>Skinned vertex: four bone indices and weights as bytes, indices into the model's skeleton.</summary>
	[System.Runtime.InteropServices.StructLayout( System.Runtime.InteropServices.LayoutKind.Sequential, Pack = 1 )]
	struct SkinnedVertex
	{
		[VertexLayout.Position] public Vector3 Position;
		[VertexLayout.Normal] public Vector3 Normal;
		[VertexLayout.Tangent] public Vector4 Tangent;
		[VertexLayout.TexCoord] public Vector2 TexCoord;
		[VertexLayout.BlendIndices] public Color32 BlendIndices;
		[VertexLayout.BlendWeight] public Color32 BlendWeights;
	}

	/// <summary>Four weights as bytes that add up to 255 (the largest takes the rounding error).</summary>
	static Color32 PackWeights( ReadOnlySpan<float> w )
	{
		Span<int> b = stackalloc int[4];
		var sum = 0;
		var largest = 0;
		for ( var k = 0; k < 4; k++ )
		{
			b[k] = (int)MathF.Round( Math.Clamp( w[k], 0, 1 ) * 255 );
			sum += b[k];
			if ( b[k] > b[largest] ) largest = k;
		}

		b[largest] = Math.Clamp( b[largest] + 255 - sum, 0, 255 );
		return new Color32( (byte)b[0], (byte)b[1], (byte)b[2], (byte)b[3] );
	}

	protected override object Load()
	{
		var mesh = W2Mesh.Parse( file.Bundle.Read( file ) );
		var bufferPath = mesh.BufferPath( BundleIndex.NormalizePath( file.Name ) ) ?? throw new NotSupportedException( $"{file.Name}: no geometry" );
		var buffer = Host.Index.Read( bufferPath );

		// Real (UV + normal) chunks; meshes that only have position-only entries (shadow and collision proxies) use those, one per distinct buffer range.
		var real = mesh.Chunks.Where( c => !c.IsShadowOnly && c.VertexCount > 0 ).ToList();
		if ( real.Count == 0 )
			real = mesh.Chunks.Where( c => c.VertexCount > 0 ).DistinctBy( c => (c.StreamOffsets[0], c.IndexByteOffset) ).ToList();
		if ( real.Count == 0 )
			throw new NotSupportedException( $"{file.Name}: no drawable chunks" );

		// LODs are bit n of each chunk's mask; renderLODs holds the distance (metres) where each starts. A mask bit beyond the declared LODs is ignored.
		var lodCount = Math.Max( 1, mesh.LodDistances.Count );
		var lods = Enumerable.Range( 0, Math.Min( lodCount, 8 ) ).Where( l => real.Any( c => (c.LodMask & (1 << l)) != 0 ) ).ToList();
		if ( lods.Count == 0 )
			lods.Add( Enumerable.Range( 0, 8 ).First( l => real.Any( c => (c.LodMask & (1 << l)) != 0 ) ) );

		var materials = new Dictionary<int, Material>();
		var engineMeshes = new Dictionary<MeshChunk, Mesh>();
		var builder = Model.Builder.WithName( Path );

		// Skinned meshes: a skeleton from the best-fitting rig (bind pose in model space, in engine axes and inches), vertices carry skeleton indices.
		var skeleton = mesh.IsSkinned && mesh.BoneNames.Count > 0 ? Host.Rigs.Build( mesh ) : null;
		if ( skeleton is not null )
		{
			for ( var i = 0; i < skeleton.Names.Length; i++ )
			{
				SkeletonAxes.ToEngine( skeleton.ModelBind[i], out var bonePosition, out var boneRotation );
				builder.AddBone( skeleton.Names[i], new Vector3( bonePosition.X, bonePosition.Y, bonePosition.Z ) * MetresToInches, new Rotation( boneRotation.X, boneRotation.Y, boneRotation.Z, boneRotation.W ), skeleton.Parents[i] < 0 ? null : skeleton.Names[skeleton.Parents[i]] );
			}
		}

		foreach ( var lod in lods )
		{
			foreach ( var chunk in real.Where( c => (c.LodMask & (1 << lod)) != 0 ) )
			{
				if ( !engineMeshes.TryGetValue( chunk, out var engineMesh ) )
				{
					var geometry = mesh.Decode( chunk, buffer );
					var vertices = new Vertex[geometry.Positions.Length];
					var low = new Vector3( float.MaxValue );
					var high = new Vector3( float.MinValue );
					for ( var i = 0; i < vertices.Length; i++ )
					{
						var t = ConvertDirection( geometry.Tangents[i] );
						vertices[i] = new Vertex( Convert( geometry.Positions[i] ), ConvertDirection( geometry.Normals[i] ), t, new Vector4( geometry.Uvs[i].X, geometry.Uvs[i].Y, 0, 0 ) );
						low = Vector3.Min( low, vertices[i].Position );
						high = Vector3.Max( high, vertices[i].Position );
					}

					if ( !materials.TryGetValue( chunk.MaterialId, out var material ) )
						materials[chunk.MaterialId] = material = MeshMaterials.Create( Host, mesh, chunk.MaterialId, $"{(Path.EndsWith( ".vmdl" ) ? Path[..^5] : Path)}_{chunk.MaterialId}.vmat" );

					// Measured: RED triangles are clockwise seen from the front, and the engine culls them as back faces, so swap two indices of every triangle.
					var indices = geometry.Indices;
					for ( var t = 0; t + 2 < indices.Length; t += 3 )
						(indices[t + 1], indices[t + 2]) = (indices[t + 2], indices[t + 1]);

					engineMesh = new Mesh( material );
					if ( skeleton is not null && geometry.BoneIndices is { } boneIds && geometry.BoneWeights is { } boneWeights )
					{
						var skinned = new SkinnedVertex[vertices.Length];
						for ( var i = 0; i < skinned.Length; i++ )
						{
							var ids = new byte[4];
							for ( var k = 0; k < 4; k++ )
							{
								var id = boneIds[i * 4 + k];
								ids[k] = boneWeights[i * 4 + k] > 0 && id < skeleton.MeshBoneToBone.Length ? (byte)skeleton.MeshBoneToBone[id] : (byte)0;
							}

							skinned[i] = new SkinnedVertex { Position = vertices[i].Position, Normal = vertices[i].Normal, Tangent = new Vector4( ConvertDirection( geometry.Tangents[i] ), 1 ), TexCoord = new Vector2( geometry.Uvs[i].X, geometry.Uvs[i].Y ), BlendIndices = new Color32( ids[0], ids[1], ids[2], ids[3] ), BlendWeights = PackWeights( boneWeights.AsSpan( i * 4, 4 ) ) };
						}

						engineMesh.CreateVertexBuffer( skinned.Length, skinned.AsSpan() );
					}
					else
					{
						engineMesh.CreateVertexBuffer( vertices.Length, vertices.AsSpan() );
					}

					engineMesh.CreateIndexBuffer( geometry.Indices.Length, geometry.Indices.AsSpan() );
					// CreateVertexBuffer does not compute bounds (only CreateBuffers does), and a mesh with default bounds is culled as a point at the model origin.
					if ( vertices.Length > 0 )
						engineMesh.Bounds = new BBox( low, high );
					engineMeshes[chunk] = engineMesh;
				}

				builder.AddMesh( engineMesh, lod );
			}

			if ( lod > 0 && lod < mesh.LodDistances.Count )
				builder.WithLodDistance( lod, mesh.LodDistances[lod] * MetresToInches );
		}

		// The builder leaves the model bounds unset (reported as +-float.MaxValue), so give it the mesh's box in engine space.
		var corner0 = Convert( mesh.BoundsMin );
		var corner1 = Convert( mesh.BoundsMax );
		var bounds = new BBox( Vector3.Min( corner0, corner1 ), Vector3.Max( corner0, corner1 ) );
		builder.WithViewBounds( bounds ).WithHullBounds( bounds );

		return builder.Create();
	}
}

/// <summary>Maps a Witcher 3 material instance (Diffuse/Normal texture handles, alpha test and two-sided from its graph) onto the mount shader tw3_standard, with the stock complex shader as a fallback.</summary>
static class MeshMaterials
{
	static readonly Sandbox.Diagnostics.Logger Log = new( "witcher3" );

	static Texture? flatNormal;

	/// <summary>A 1x1 normal map pointing straight out, for materials without one (an unset g_tNormal draws the engine's error checkerboard). Created on first use, on the main thread.</summary>
	static Texture FlatNormal => flatNormal is { } t && t.IsValid() ? t : flatNormal = Texture.Create( 1, 1, ImageFormat.RGBA8888 ).WithData( new byte[] { 128, 128, 255, 255 } ).WithMips( 1 ).WithStaticUsage().Finish();

	/// <summary>What a material chain says about drawing: the textures, the graph it ends in and an instance-level alpha test switch.</summary>
	sealed class Traits
	{
		public string? Diffuse, Normal, GraphPath;
		public bool? EnableMask;
		/// <summary>Float and colour parameters of the chain (a child's value wins), used to approximate opacity and base colour of blended materials.</summary>
		public readonly Dictionary<string, double> Scalars = new( StringComparer.OrdinalIgnoreCase );
		public readonly Dictionary<string, (byte R, byte G, byte B, byte A)> Colors = new( StringComparer.OrdinalIgnoreCase );
	}

	static readonly Dictionary<(byte, byte, byte, byte), Texture> solidTextures = new();

	/// <summary>A 1x1 texture of one colour (for blended materials that have a colour parameter and no diffuse texture).</summary>
	static Texture Solid( (byte R, byte G, byte B, byte A) c )
	{
		if ( solidTextures.TryGetValue( c, out var cached ) && cached.IsValid() )
			return cached;

		return solidTextures[c] = Texture.Create( 1, 1, ImageFormat.RGBA8888 ).WithData( new[] { c.R, c.G, c.B, c.A } ).WithMips( 1 ).WithStaticUsage().Finish();
	}

	/// <summary>
	/// Sets the opacity knobs of tw3_standard for a blended material. The cooked graph holds no shading code, but the game's compiled pixel shaders do: the opacity expressions of the
	/// blended graphs that meshes use were read out of them (Tw3.Tool shader-alpha, docs\FORMATS.md) and are reproduced here for the graphs listed. Every expression also multiplies by a per-draw
	/// opacity (cb2[2].w, taken as 1 for a placed mesh). A parameter is the instance's value or else the graph's default. Graphs not listed get a guess: a parameter named Opacity,
	/// else the diffuse alpha when there is a texture, else a flat 0.5; Transparency, soft_alpha, alpha_multiplier and similar are graph-specific gains in the data and are not used there.
	/// Not reproduced: graphs whose opacity needs time, noise or lit reflection terms, and the foam term of fx/environment/rivers/m_river_vertex_offset (only its soft depth fade is applied).
	/// </summary>
	/// <returns>True if the graph has a known profile.</returns>
	static bool ApplyOpacity( Material material, Traits traits, GraphFlags graph, string graphPath )
	{
		double Param( string name, double fallback = 0 ) => traits.Scalars.TryGetValue( name, out var v ) ? v : graph.Defaults.TryGetValue( name, out var d ) ? d : fallback;

		switch ( graphPath.Replace( '\\', '/' ).ToLowerInvariant() )
		{
			case "engine/materials/graphs/transparent_reflective.w2mg":
				// water: sat( sat( Depth * (sceneZ - pixelZ) ) * pow( dot( V, N ), 0.3 ) * (1 - sat( (dist - FadeinDistance) / (FadeoutDistance - FadeinDistance) )) )
				material.Set( "g_flSoftDepth", (float)Param( "Depth" ) );
				material.Set( "g_flFresnelPower", 0.3f );
				material.Set( "g_vFadeOut", new Vector2( (float)Param( "FadeinDistance" ), (float)Param( "FadeoutDistance" ) ) );
				return true;

			case "dlc/bob/data/fx/environment/water/m_river_vertex_offset.w2mg":
			case "fx/environment/rivers/m_river_vertex_offset_bob.w2mg":
			case "fx/environment/rivers/m_river_vertex_offset.w2mg":
				// rivers: sat( soft_alpha * (sceneZ - pixelZ) ) (the last one also has a foam term, left out)
				material.Set( "g_flSoftDepth", (float)Param( "soft_alpha" ) );
				return true;

			case "environment/shaders/special/night_lights/glow_plane_shader.w2mg":
				// sat( per-draw opacity ): fully opaque for a placed mesh
				return true;

			case "dlc/ep1/data/fx/cutscenes/cs604_world_dissipates/m_world_transparency.w2mg":
				material.Set( "g_flOpacityScale", (float)Math.Clamp( Param( "opacity", 1 ), 0, 1 ) );
				return true;

			default:
				return false;
		}
	}

	/// <summary>The fallback guess for a blended graph without a profile.</summary>
	static float GuessOpacity( Traits traits, bool hasDiffuse )
	{
		if ( traits.Scalars.TryGetValue( "Opacity", out var opacity ) )
			return (float)Math.Clamp( opacity, 0, 1 );

		return hasDiffuse ? 1 : 0.5f;
	}

	/// <summary>Draw flags of a <c>.w2mg</c> material graph (top-level properties, defaults omitted in the file).</summary>
	sealed record GraphFlags( bool Masked, bool CanOverrideMasked, bool TwoSided, string BlendMode )
	{
		/// <summary>Default values of the graph's scalar parameters (a default of 0 is omitted in the file and reads as 0).</summary>
		public Dictionary<string, double> Defaults { get; init; } = new( StringComparer.OrdinalIgnoreCase );
	}

	static readonly Dictionary<string, GraphFlags> graphCache = new( StringComparer.OrdinalIgnoreCase );

	static GraphFlags ReadGraph( Witcher3Mount host, string path )
	{
		if ( graphCache.TryGetValue( path, out var cached ) )
			return cached;

		var flags = new GraphFlags( false, false, false, "" );
		try
		{
			if ( host.Index.TryGet( path, out var entry ) )
			{
				var file = Cr2wFile.Parse( entry.Bundle.Read( entry ) );
				var chunk = file.Chunks.FirstOrDefault( c => c.TypeName == "CMaterialGraph" );
				if ( chunk is not null )
				{
					var tree = Cr2wReader.ReadChunk( file, chunk, out _ );
					bool Flag( string n ) => tree.Get( n ) is Cr2wScalar { Integer: not 0 };
					flags = new GraphFlags( Flag( "isMasked" ), Flag( "canOverrideMasked" ), Flag( "isTwoSided" ), (tree.Get( "blendMode" ) as Cr2wScalar)?.Text ?? "" );
					foreach ( var parameter in file.Chunks.Where( c => c.TypeName == "CMaterialParameterScalar" ) )
					{
						var p = Cr2wReader.ReadChunk( file, parameter, out _ );
						if ( p.Get( "parameterName" ) is Cr2wScalar { Text: { } parameterName } )
							flags.Defaults[parameterName] = (p.Get( "scalar" ) as Cr2wScalar)?.Real ?? 0;
					}
				}
			}
		}
		catch ( Exception ex )
		{
			Log.Warning( $"witcher3: material graph {path}: {ex.Message}" );
		}

		return graphCache[path] = flags;
	}

	static Material? CreateMaterial( string name, string shader )
	{
		try
		{
			var material = Material.Create( name, shader );
			return material is not null && material.IsValid() ? material : null;
		}
		catch ( Exception ex )
		{
			Log.Warning( $"witcher3: shader {shader}: {ex.Message}" );
			return null;
		}
	}

	public static Material Create( Witcher3Mount host, W2Mesh mesh, int materialId, string name )
	{
		var traits = new Traits();
		if ( materialId < mesh.Materials.Count )
			Resolve( host, mesh.File, mesh.Materials[materialId], traits, 0 );

		var graph = traits.GraphPath is { } graphPath ? ReadGraph( host, graphPath ) : new GraphFlags( false, false, false, "" );
		// An instance's enableMask turns alpha testing on where the graph lets it; a graph can also be masked outright.
		var alphaTest = graph.Masked || (graph.CanOverrideMasked && traits.EnableMask == true);

		// The mount's own shader (diffuse, normal, alpha test, two-sided); the stock complex shader if it did not load.
		var material = CreateMaterial( name, "shaders/tw3_standard.shader" );
		var custom = material is not null;
		material ??= Material.Create( name, "shaders/complex.shader" );

		material.Set( "g_tColor", Texture.White );
		material.Set( "g_tNormal", FlatNormal );
		if ( !custom )
		{
			material.Set( "Roughness", 0.8f );
			material.Set( "Metalness", 0f );
			// An unset g_tAmbientOcclusion makes the stock shader read the engine's black and purple error checkerboard as an occlusion mask: dark chessboard squares across every surface.
			material.Set( "g_tAmbientOcclusion", Texture.White );
		}

		if ( alphaTest )
			material.SetFeature( "F_ALPHA_TEST", 1 );
		if ( graph.TwoSided )
			material.SetFeature( "F_RENDER_BACKFACES", 1 );

		// Graph blend modes: RBM_AlphaBlend (the engine's spelling) and RBM_Addtive (sic). Only the mount shader has the blend features.
		var blended = custom && graph.BlendMode is "RBM_AlphaBlend" or "RBM_Addtive";
		if ( blended )
		{
			material.SetFeature( "F_TRANSLUCENT", 1 );
			if ( graph.BlendMode == "RBM_Addtive" )
				material.SetFeature( "F_ADDITIVE_BLEND", 1 );
			if ( !ApplyOpacity( material, traits, graph, traits.GraphPath! ) )
			{
				material.Set( "g_flOpacityScale", GuessOpacity( traits, traits.Diffuse is not null ) );
				material.Set( "g_flDiffuseAlphaMix", traits.Diffuse is not null ? 1f : 0f );
			}
		}

		if ( traits.Diffuse is not null && Load( traits.Diffuse ) is { } color )
			material.Set( "g_tColor", color );
		else if ( blended )
		{
			// No diffuse texture: take the first colour parameter as a flat base colour.
			foreach ( var colourName in new[] { "DeepColor", "color", "colour", "color_multiply" } )
				if ( traits.Colors.TryGetValue( colourName, out var c ) )
				{
					material.Set( "g_tColor", Solid( c ) );
					break;
				}
		}
		if ( traits.Normal is not null && Load( traits.Normal ) is { } n )
			material.Set( "g_tNormal", n );

		return material;
	}

	/// <summary>A plain opaque material on the mount shader with one diffuse texture (terrain tiles).</summary>
	public static Material CreateTerrain( string name, Texture diffuse )
	{
		var material = CreateMaterial( name, "shaders/tw3_standard.shader" ) ?? Material.Create( name, "shaders/complex.shader" );
		material.Set( "g_tColor", diffuse );
		material.Set( "g_tNormal", FlatNormal );
		return material;
	}

	/// <summary>
	/// A terrain tile's material: the mount's terrain shader with the tile's control map, its macro colour map and the world's ground textures, one 2D texture per slice of the ground array
	/// (<c>&lt;array&gt;.slice&lt;n&gt;</c>, see ArraySliceLoader) bound as g_tGround0 ... g_tGround30. Falls back to the macro map on the plain shader when the ground textures are missing.
	/// </summary>
	public static Material CreateTerrain( string name, Texture macro, Texture control, int controlRes, string? groundArray, int groundSlices, IReadOnlyList<float[]> textureParams )
	{
		var material = groundArray is not null ? CreateMaterial( name, "shaders/tw3_terrain.shader" ) : null;
		if ( material is null )
			return CreateTerrain( name, macro );

		material.Set( "g_tControl", control );
		material.Set( "g_tMacro", macro );
		material.Set( "g_flControlRes", (float)controlRes );
		// Slope blend width per ground texture: val.x of the world's textureParams entries (read from the game's pixel shader), four to a vector.
		for ( var vector = 0; vector < 8; vector++ )
		{
			float Soft( int k ) => vector * 4 + k < textureParams.Count ? textureParams[vector * 4 + k][0] : 0.25f;
			material.Set( $"g_vSoft{vector}", new Vector4( Soft( 0 ), Soft( 1 ), Soft( 2 ), Soft( 3 ) ) );
		}

		for ( var slice = 0; slice < Math.Min( groundSlices, 31 ); slice++ )
			if ( Load( $"{groundArray}.slice{slice}" ) is { } ground )
				material.Set( $"g_tGround{slice}", ground );

		return material;
	}


	/// <summary>Loads a mounted texture by depot path (arrays included), or null.</summary>
	public static Texture? LoadTexture( string depotPath ) => Load( depotPath );

	static Texture? Load( string depotPath )
	{
		try
		{
			var texture = Texture.Load( $"mount://witcher3/{BundleIndex.NormalizePath( depotPath )}.vtex" );
			if ( texture is not null && texture.IsValid() )
				return texture;

			Log.Warning( $"witcher3: texture {depotPath} did not load" );
		}
		catch ( Exception ex )
		{
			Log.Warning( $"witcher3: texture {depotPath}: {ex.Message}" );
		}

		return null;
	}

	/// <summary>Collects Diffuse, Normal and enableMask, a child's value winning over its base material's, and the graph the chain ends in (.w2mi chains, depth-limited).</summary>
	static void Resolve( Witcher3Mount host, Cr2wFile file, MaterialRef reference, Traits traits, int depth )
	{
		if ( depth > 4 )
			return;

		if ( reference.ImportPath is { } graphImport && graphImport.EndsWith( ".w2mg", StringComparison.OrdinalIgnoreCase ) )
		{
			traits.GraphPath ??= graphImport;
			return;
		}

		Cr2wFile owner = file;
		int chunkIndex;
		if ( reference.ChunkIndex >= 0 )
			chunkIndex = reference.ChunkIndex;
		else if ( reference.ImportPath is { } path && path.EndsWith( ".w2mi", StringComparison.OrdinalIgnoreCase ) && host.Index.TryGet( path, out var imported ) )
		{
			owner = Cr2wFile.Parse( imported.Bundle.Read( imported ) );
			chunkIndex = owner.Chunks.ToList().FindIndex( c => c.TypeName == "CMaterialInstance" );
			if ( chunkIndex < 0 )
				return;
		}
		else
			return;

		var chunk = owner.Chunks[chunkIndex];
		if ( chunk.TypeName != "CMaterialInstance" )
			return;

		var properties = Cr2wReader.ReadChunk( owner, chunk, out var end );
		foreach ( var p in owner.ReadParameters( chunk, end ) )
		{
			if ( p.Value is Cr2wScalar { } number && p.TypeName == "Float" )
				traits.Scalars.TryAdd( p.Name, number.Real );
			else if ( p.Value is Cr2wStruct { } colour && p.TypeName == "Color" )
			{
				byte Channel( string n ) => (byte)Math.Clamp( (colour.Get( n ) as Cr2wScalar)?.Integer ?? 255, 0, 255 );
				traits.Colors.TryAdd( p.Name, (Channel( "Red" ), Channel( "Green" ), Channel( "Blue" ), Channel( "Alpha" )) );
			}

			if ( p.Value is not Cr2wScalar { Integer: < 0 } handle || !p.TypeName.StartsWith( "handle:", StringComparison.Ordinal ) )
				continue;

			var texture = owner.Imports[(int)-handle.Integer - 1].Path;
			if ( p.Name == "Diffuse" ) traits.Diffuse ??= texture;
			else if ( p.Name == "Normal" ) traits.Normal ??= texture;
		}

		if ( properties.Get( "enableMask" ) is Cr2wScalar mask )
			traits.EnableMask ??= mask.Integer != 0;

		if ( properties.Get( "baseMaterial" ) is Cr2wScalar { Integer: < 0 } baseRef )
			Resolve( host, owner, new MaterialRef( -1, owner.Imports[(int)-baseRef.Integer - 1].Path ), traits, depth + 1 );
	}
}
