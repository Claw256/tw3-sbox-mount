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
	internal const float MetresToInches = 39.3700787f;

	internal static Vector3 Convert( System.Numerics.Vector3 v ) => new Vector3( v.Y, -v.X, v.Z ) * MetresToInches;
	static Vector3 ConvertDirection( System.Numerics.Vector3 v ) => new Vector3( v.Y, -v.X, v.Z );

	/// <summary>Skinned vertex: four bone indices and weights as bytes, indices into the model's skeleton.</summary>
	[System.Runtime.InteropServices.StructLayout( System.Runtime.InteropServices.LayoutKind.Sequential, Pack = 1 )]
	struct SkinnedVertex
	{
		[VertexLayout.Position] public Vector3 Position;
		[VertexLayout.Normal] public Vector3 Normal;
		[VertexLayout.Tangent] public Vector4 Tangent;
		[VertexLayout.TexCoord] public Vector4 TexCoord;
		[VertexLayout.Color] public Color32 Color;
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

	protected override async Task<object> LoadAsync()
	{
		Witcher3Mount.Trace( "mesh", Path );
		var mesh = W2Mesh.Parse( file.Bundle.Read( file ) );
		var bufferPath = mesh.BufferPath( BundleIndex.NormalizePath( file.Name ) ) ?? throw new NotSupportedException( $"{file.Name}: no geometry" );
		var buffer = Host.Index.Read( bufferPath );

		// Real (UV + normal) chunks; meshes that only have position-only entries (shadow and collision proxies) use those, one per distinct buffer range.
		var real = MeshLods.RealChunks( mesh );
		if ( real.Count == 0 )
			throw new NotSupportedException( $"{file.Name}: no drawable chunks" );

		// Chunks on the engine's volume material are invisible helper boxes in the game (position-only; the "_no_volume" twin of such a mesh is the same minus that chunk).
		// Drawn here they hide the real geometry as a white box. A mesh that is nothing but volumes keeps them.
		var visible = real.Where( c => !MeshMaterials.IsVolume( Host, mesh, c.MaterialId ) ).ToList();
		if ( visible.Count > 0 )
			real = visible;

		// LODs are bit n of each chunk's mask; renderLODs holds the distance (metres) where each starts. A mask bit beyond the declared LODs is ignored.
		var lods = MeshLods.Levels( real, mesh.LodDistances.Count, Witcher3Mount.Switch( "onelod" ) );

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

		// The engine shows LOD n of a model only if meshes were added at level n, and a model with nothing at level 0 draws nothing up close (its shadow still shows),
		// so the LODs this mesh uses are numbered 0, 1, 2 ... whatever bits its chunks carry. Collision is built from the most detailed one.
		var collision = new Dictionary<MeshChunk, (Vector3[] Positions, int[] Indices)>();
		var collisionChunks = new List<MeshChunk>();
		for ( var level = 0; level < lods.Count; level++ )
		{
			var lod = lods[level];
			var levelChunks = real.Where( c => (c.LodMask & (1 << lod)) != 0 ).ToList();
			if ( level == 0 && skeleton is null )
				collisionChunks = levelChunks;

			foreach ( var chunk in levelChunks )
			{
				if ( !engineMeshes.TryGetValue( chunk, out var engineMesh ) )
				{
					var geometry = mesh.Decode( chunk, buffer );
					var useTangentSigns = geometry.TangentSigns is not null && !Witcher3Mount.Switch( "notangentsign" );
					var vertices = new Vertex[geometry.Positions.Length];
					var low = new Vector3( float.MaxValue );
					var high = new Vector3( float.MinValue );
					for ( var i = 0; i < vertices.Length; i++ )
					{
						var t = ConvertDirection( geometry.Tangents[i] );
						var uv1 = geometry.Uvs1 is not null ? geometry.Uvs1[i] : default;
						vertices[i] = new Vertex( Convert( geometry.Positions[i] ), ConvertDirection( geometry.Normals[i] ), t, new Vector4( geometry.Uvs[i].X, geometry.Uvs[i].Y, uv1.X, uv1.Y ) );
						// The Vertex constructor gives every vertex a bitangent sign of -1; vertices on a mirrored UV island carry +1 in the data (W2Mesh TangentSigns).
						if ( useTangentSigns )
							vertices[i].Tangent = new Vector4( t.x, t.y, t.z, geometry.TangentSigns![i] );
						if ( geometry.Colors is not null )
							vertices[i].Color = new Color32( geometry.Colors[i * 4], geometry.Colors[i * 4 + 1], geometry.Colors[i * 4 + 2], geometry.Colors[i * 4 + 3] );
						low = Vector3.Min( low, vertices[i].Position );
						high = Vector3.Max( high, vertices[i].Position );
					}

					if ( !materials.TryGetValue( chunk.MaterialId, out var material ) )
						materials[chunk.MaterialId] = material = await MeshMaterials.CreateAsync( Host, mesh, chunk.MaterialId, $"{(Path.EndsWith( ".vmdl" ) ? Path[..^5] : Path)}_{chunk.MaterialId}.vmat" );

					// Measured: RED triangles are clockwise seen from the front, and the engine culls them as back faces, so swap two indices of every triangle.
					var indices = geometry.Indices;
					for ( var t = 0; t + 2 < indices.Length; t += 3 )
						(indices[t + 1], indices[t + 2]) = (indices[t + 2], indices[t + 1]);

					if ( skeleton is null )
						collision[chunk] = (vertices.Select( v => v.Position ).ToArray(), indices.Select( i => (int)i ).ToArray());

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

							var uv1 = geometry.Uvs1 is not null ? geometry.Uvs1[i] : default;
							var color = geometry.Colors is not null ? new Color32( geometry.Colors[i * 4], geometry.Colors[i * 4 + 1], geometry.Colors[i * 4 + 2], geometry.Colors[i * 4 + 3] ) : Color32.White;
							skinned[i] = new SkinnedVertex { Position = vertices[i].Position, Normal = vertices[i].Normal, Tangent = new Vector4( ConvertDirection( geometry.Tangents[i] ), useTangentSigns ? geometry.TangentSigns![i] : 1 ), TexCoord = new Vector4( geometry.Uvs[i].X, geometry.Uvs[i].Y, uv1.X, uv1.Y ), Color = color, BlendIndices = new Color32( ids[0], ids[1], ids[2], ids[3] ), BlendWeights = PackWeights( boneWeights.AsSpan( i * 4, 4 ) ) };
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

			if ( level > 0 && lod < mesh.LodDistances.Count )
				builder.WithLodDistance( level, mesh.LodDistances[lod] * MetresToInches );
		}

		// Collision: by default the game's own shapes from collision.cache (CacheCollision; boxes, spheres, capsules, hulls, static triangle meshes). A mesh without a cache entry
		// gets no collision (in White Orchard those are hay decals, ivy, puddles, rope fences, shutters: things the game does not collide with); the "decompfallback" switch gives
		// them the render geometry below instead. "nocachecollision" uses the render geometry for every mesh ("meshcollision" also forces that path). Skinned meshes get none.
		var decompose = !Witcher3Mount.Switch( "nocollision" );
		if ( decompose && skeleton is null && !Witcher3Mount.Switch( "nocachecollision" ) && !Witcher3Mount.Switch( "meshcollision" ) )
		{
			if ( CacheCollision.Add( builder, Host, file.Name ) is { } cached )
			{
				Witcher3Mount.Trace( "collision", $"{Path}: cache {cached.Boxes} boxes, {cached.Spheres} spheres, {cached.Capsules} capsules, {cached.Hulls} hulls, {cached.Meshes} meshes, {cached.Skipped} skipped" );
				decompose = false;
			}
			else if ( !Witcher3Mount.Switch( "decompfallback" ) )
				decompose = false;
		}

		// Without physics geometry the engine falls back to a box. Exact triangle-mesh collision from the most detailed LOD (static; the engine cannot simulate it).
		var collisionPositions = new List<Vector3>();
		var collisionIndices = new List<int>();
		foreach ( var chunk in collisionChunks.Where( collision.ContainsKey ) )
		{
			var (positions, triangles) = collision[chunk];
			var first = collisionPositions.Count;
			collisionPositions.AddRange( positions );
			collisionIndices.AddRange( triangles.Select( i => first + i ) );
		}

		if ( collisionIndices.Count >= 3 && decompose )
		{
			if ( Witcher3Mount.Switch( "meshcollision" ) )
			{
				// Exact, but the engine cannot simulate a triangle mesh: such a model stays where it is (a physics gun cannot move it).
				builder.AddCollisionMesh( collisionPositions, collisionIndices );
			}
			else
			{
				// A handful of convex hulls that follow the shape; hulls are simulated, so the physics gun can move the model.
				var points = collisionPositions.Select( p => new System.Numerics.Vector3( p.x, p.y, p.z ) ).ToList();
				foreach ( var hull in ConvexDecomposition.Decompose( points, collisionIndices ) )
					builder.AddCollisionHull( hull.Select( p => new Vector3( p.X, p.Y, p.Z ) ).ToList() );
			}
		}

		// The builder leaves the model bounds unset (reported as +-float.MaxValue), so give it the mesh's box in engine space.
		var corner0 = Convert( mesh.BoundsMin );
		var corner1 = Convert( mesh.BoundsMax );
		var bounds = new BBox( Vector3.Min( corner0, corner1 ), Vector3.Max( corner0, corner1 ) );
		builder.WithViewBounds( bounds ).WithHullBounds( bounds );

		return builder.Create();
	}
}

/// <summary>Maps a Witcher 3 material instance (texture handles, alpha test and two-sided from its graph) onto the generated shader of its (graph, flags) when the registry has one (docs\SHADERGEN_WIRING.md), else onto the mount shader tw3_standard, with the stock complex shader as a fallback.</summary>
static class MeshMaterials
{
	static readonly Sandbox.Diagnostics.Logger Log = new( "witcher3" );

	static Texture? flatNormal;

	/// <summary>A 1x1 normal map pointing straight out, for materials without one (an unset g_tNormal draws the engine's error checkerboard). Created on first use, on the main thread.</summary>
	static Texture FlatNormal => flatNormal is { } t && t.IsValid() ? t : flatNormal = Texture.Create( 1, 1, ImageFormat.RGBA8888 ).WithData( new byte[] { 128, 128, 255, 255 } ).WithMips( 1 ).WithStaticUsage().Finish();

	/// <summary>What a material chain says about drawing: the textures, the graph it ends in and an instance-level alpha test switch.</summary>
	sealed class Traits
	{
		public string? Diffuse, Normal, DetailNormal, GraphPath;
		public bool? EnableMask;
		/// <summary>Every handle: parameter of the chain by parameter name, a child's value winning over its base material's (as the scalars): depot paths for the generated shaders' g_t_ inputs.</summary>
		public readonly Dictionary<string, string> Textures = new( StringComparer.OrdinalIgnoreCase );
		/// <summary>Float and colour parameters of the chain (a child's value wins), used to approximate opacity and base colour of blended materials.</summary>
		public readonly Dictionary<string, double> Scalars = new( StringComparer.OrdinalIgnoreCase );
		public readonly Dictionary<string, (byte R, byte G, byte B, byte A)> Colors = new( StringComparer.OrdinalIgnoreCase );
		/// <summary>Vector parameters of the chain (a child's value wins): X, Y, Z, W.</summary>
		public readonly Dictionary<string, (double X, double Y, double Z, double W)> Vectors = new( StringComparer.OrdinalIgnoreCase );
	}

	static readonly Dictionary<(byte, byte, byte, byte), Texture> solidTextures = new();

	/// <summary>A 1x1 texture of one colour (for blended materials that have a colour parameter and no diffuse texture).</summary>
	static Texture Solid( (byte R, byte G, byte B, byte A) c )
	{
		if ( solidTextures.TryGetValue( c, out var cached ) && cached.IsValid() )
			return cached;

		return solidTextures[c] = Texture.Create( 1, 1, ImageFormat.RGBA8888 ).WithData( new[] { c.R, c.G, c.B, c.A } ).WithMips( 1 ).WithStaticUsage().Finish();
	}

	/// <summary>One parameter a generated shader declares an input for (docs\SHADERGEN_WIRING.md): its kind (s scalar, v vector or colour in 0-1, t texture) and the graph's default value.</summary>
	sealed record GraphInput( char Kind, double X, double Y, double Z, double W );

	/// <summary>Draw flags of a <c>.w2mg</c> material graph (top-level properties, defaults omitted in the file).</summary>
	sealed record GraphFlags( bool Masked, bool CanOverrideMasked, bool TwoSided, string BlendMode )
	{
		/// <summary>Default values of the graph's scalar parameters (a default of 0 is omitted in the file and reads as 0).</summary>
		public Dictionary<string, double> Defaults { get; init; } = new( StringComparer.OrdinalIgnoreCase );

		/// <summary>Default values of the graph's colour parameters.</summary>
		public Dictionary<string, (byte R, byte G, byte B, byte A)> Colors { get; init; } = new( StringComparer.OrdinalIgnoreCase );

		/// <summary>Every parameter the graph declares, for binding the generated shader inputs (g_fl_ / g_v_ / g_t_ + the sanitised name). Unlike <see cref="Defaults"/> an omitted scalar is 1.0 here, the game's rule (docs\SHADER_FORMULAS.md section 11).</summary>
		public Dictionary<string, GraphInput> Inputs { get; init; } = new( StringComparer.OrdinalIgnoreCase );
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
						{
							flags.Defaults[parameterName] = (p.Get( "scalar" ) as Cr2wScalar)?.Real ?? 0;
							// The generated input g_fl_<name>: an omitted scalar is 1.0 in the game, not 0 (docs\SHADER_FORMULAS.md section 11).
							flags.Inputs[parameterName] = new GraphInput( 's', (p.Get( "scalar" ) as Cr2wScalar)?.Real ?? 1.0, 0, 0, 0 );
						}
					}

					foreach ( var parameter in file.Chunks.Where( c => c.TypeName == "CMaterialParameterColor" ) )
					{
						var p = Cr2wReader.ReadChunk( file, parameter, out _ );
						if ( p.Get( "parameterName" ) is Cr2wScalar { Text: { } parameterName } && p.Get( "color" ) is Cr2wStruct colour )
						{
							byte Channel( string n ) => (byte)Math.Clamp( (colour.Get( n ) as Cr2wScalar)?.Integer ?? 0, 0, 255 );
							flags.Colors[parameterName] = (Channel( "Red" ), Channel( "Green" ), Channel( "Blue" ), Channel( "Alpha" ));
							// The generated input g_v_<name>: raw bytes / 255, no sRGB conversion (the game's shaders decode with pow( x, 2.2 ) themselves).
							flags.Inputs[parameterName] = new GraphInput( 'v', Channel( "Red" ) / 255.0, Channel( "Green" ) / 255.0, Channel( "Blue" ) / 255.0, Channel( "Alpha" ) / 255.0 );
						}
					}

					// Vector and texture parameters: a generated shader declares g_v_<name> (default (0,0,0,0) when no value is written) and g_t_<name> for each of them.
					foreach ( var parameter in file.Chunks.Where( c => c.TypeName is "CMaterialParameterVector" or "CMaterialParameterTexture" ) )
					{
						var p = Cr2wReader.ReadChunk( file, parameter, out _ );
						if ( p.Get( "parameterName" ) is not Cr2wScalar { Text: { } parameterName } )
							continue;

						if ( parameter.TypeName == "CMaterialParameterTexture" )
							flags.Inputs[parameterName] = new GraphInput( 't', 0, 0, 0, 0 );
						else if ( p.Fields.FirstOrDefault( f => f.Name != "parameterName" && f.Value is Cr2wStruct )?.Value is Cr2wStruct vector )
						{
							double Component( string n ) => (vector.Get( n ) as Cr2wScalar)?.Real ?? 0;
							flags.Inputs[parameterName] = new GraphInput( 'v', Component( "X" ), Component( "Y" ), Component( "Z" ), Component( "W" ) );
						}
						else
							flags.Inputs[parameterName] = new GraphInput( 'v', 0, 0, 0, 0 );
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

	static Material? CreateMaterial( string name, Shader shader )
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

	/// <summary>The declared name of a generated shader input: g_fl_ / g_v_ / g_t_ + the parameter name with every character that is not a letter or digit replaced by _ (the generator's rule, docs\SHADERGEN_WIRING.md).</summary>
	static string InputName( string prefix, string name ) => prefix + System.Text.RegularExpressions.Regex.Replace( name, "[^A-Za-z0-9]", "_" );

	/// <summary>The generator's declared default texture (docs\SHADERGEN_WIRING.md): grey, or a flat normal map for Normal-like names.</summary>
	static Texture DefaultTexture( string name ) => name.Contains( "normal", StringComparison.OrdinalIgnoreCase ) ? FlatNormal : Solid( (128, 128, 128, 255) );

	/// <summary>
	/// Binds every input of a generated shader by its declared name (g_fl_ / g_v_ / g_t_ + the sanitised parameter name): the graph's parameter defaults first (exactly the values the
	/// generator bakes into the shader inputs; an omitted scalar is 1.0, docs\SHADER_FORMULAS.md section 11), then the material chain's values, which win. Textures bind from the chain's
	/// texture map and fall back to the generator's default, so no declared texture input is left unbound (an unbound one draws the engine's error checkerboard). Colours bind as raw
	/// bytes / 255, with no sRGB conversion: the game's shaders decode with pow( x, 2.2 ) themselves.
	/// </summary>
	static void BindGeneratedInputs( Material material, Traits traits, GraphFlags graph )
	{
		foreach ( var (name, input) in graph.Inputs )
			switch ( input.Kind )
			{
				case 's': material.Set( InputName( "g_fl_", name ), (float)input.X ); break;
				case 'v': material.Set( InputName( "g_v_", name ), new Vector4( (float)input.X, (float)input.Y, (float)input.Z, (float)input.W ) ); break;
				case 't': material.Set( InputName( "g_t_", name ), DefaultTexture( name ) ); break;
			}

		foreach ( var (name, value) in traits.Scalars )
			material.Set( InputName( "g_fl_", name ), (float)value );
		foreach ( var (name, value) in traits.Vectors )
			material.Set( InputName( "g_v_", name ), new Vector4( (float)value.X, (float)value.Y, (float)value.Z, (float)value.W ) );
		foreach ( var (name, value) in traits.Colors )
			material.Set( InputName( "g_v_", name ), new Vector4( value.R / 255f, value.G / 255f, value.B / 255f, value.A / 255f ) );

		// Every generated shader declares the texture inputs g_t_Diffuse and g_t_Normal (docs\SHADERGEN_WIRING.md): bind every texture of the chain under its declared name and those
		// two even when the chain declares neither.
		var skipTex = Witcher3Mount.Switch( "notex" );
		foreach ( var name in traits.Textures.Keys.Concat( new[] { "Diffuse", "Normal" } ).Distinct( StringComparer.OrdinalIgnoreCase ) )
		{
			var texture = !skipTex && traits.Textures.TryGetValue( name, out var path ) ? Load( path ) : null;
			material.Set( InputName( "g_t_", name ), texture ?? DefaultTexture( name ) );
		}
	}

	/// <summary>True if the material's chain ends in the engine's volume graph (an invisible helper volume, not drawn by the game).</summary>
	public static bool IsVolume( Witcher3Mount host, W2Mesh mesh, int materialId )
	{
		if ( materialId >= mesh.Materials.Count )
			return false;

		var traits = new Traits();
		Resolve( host, mesh.File, mesh.Materials[materialId], traits, 0 );
		return traits.GraphPath?.Replace( '\\', '/' ).EndsWith( "engine/materials/defaults/volume.w2mg", StringComparison.OrdinalIgnoreCase ) == true;
	}

	/// <summary>True if any material on the mesh resolves to the flowing river graph (<c>water_shader_flow.w2mg</c>).</summary>
	public static bool IsFlowWaterMesh( Witcher3Mount host, string meshPath )
	{
		if ( !host.Index.TryGet( meshPath, out var entry ) )
			return false;

		try
		{
			var mesh = W2Mesh.Parse( entry.Bundle.Read( entry ) );
			for ( var i = 0; i < mesh.Materials.Count; i++ )
			{
				var traits = new Traits();
				Resolve( host, mesh.File, mesh.Materials[i], traits, 0 );
				if ( traits.GraphPath?.Replace( '\\', '/' ).EndsWith( "fx/environment/rivers/water_shader_flow.w2mg", StringComparison.OrdinalIgnoreCase ) == true )
					return true;
			}
		}
		catch { }

		return false;
	}

	public static async Task<Material> CreateAsync( Witcher3Mount host, W2Mesh mesh, int materialId, string name )
	{
		var traits = new Traits();
		if ( materialId < mesh.Materials.Count )
			Resolve( host, mesh.File, mesh.Materials[materialId], traits, 0 );

		var graph = traits.GraphPath is { } graphPath ? ReadGraph( host, graphPath ) : new GraphFlags( false, false, false, "" );
		var isFlowWater = traits.GraphPath?.Replace( '\\', '/' ).EndsWith( "fx/environment/rivers/water_shader_flow.w2mg", StringComparison.OrdinalIgnoreCase ) == true;
		var alphaTest = graph.Masked || (graph.CanOverrideMasked && traits.EnableMask == true);
		var isBlended = graph.BlendMode is "RBM_AlphaBlend" or "RBM_Addtive" || isFlowWater;

		if ( !Witcher3Mount.Switch( "stockshader" ) )
		{
			Shader? shader = null;
			if ( !Witcher3Mount.Switch( "nogen" ) && traits.GraphPath is { } generatedGraph )
			{
				var tag = host.ShaderBridge.ResolveColourTag( generatedGraph, isOpaque: !isBlended );
				if ( tag != 0 )
					shader = await host.ShaderBridge.GetGraphShaderAsync( generatedGraph, tag, alphaTest );
			}

			shader ??= await host.ShaderBridge.GetFallbackPbrShaderAsync();

			if ( !ThreadSafe.IsMainThread )
				await GameTask.MainThread();

			if ( shader is { IsValid: true } && CreateMaterial( name, shader ) is { } generated )
			{
				if ( alphaTest )
					generated.SetFeature( "F_ALPHA_TEST", 1 );
				if ( isBlended )
					generated.SetFeature( "F_TRANSLUCENT", 1 );
				if ( graph.BlendMode == "RBM_Addtive" )
					generated.SetFeature( "F_ADDITIVE_BLEND", 1 );
				if ( graph.TwoSided )
					generated.SetFeature( "F_RENDER_BACKFACES", 1 );

				BindGeneratedInputs( generated, traits, graph );
				return generated;
			}
		}

		if ( !ThreadSafe.IsMainThread )
			await GameTask.MainThread();

		// Last-resort engine stock fallback (stockshader switch or shader compiler failure).
		var fallback = Material.Create( name, "shaders/complex.shader" );
		fallback.Set( "g_tColor", !Witcher3Mount.Switch( "notex" ) && traits.Diffuse is not null ? Load( traits.Diffuse ) ?? Texture.White : Texture.White );
		fallback.Set( "g_tNormal", !Witcher3Mount.Switch( "notex" ) && traits.Normal is not null ? Load( traits.Normal ) ?? FlatNormal : FlatNormal );
		fallback.Set( "Roughness", 0.8f );
		fallback.Set( "Metalness", 0f );
		fallback.Set( "g_tAmbientOcclusion", Texture.White );
		if ( alphaTest )
		{
			fallback.SetFeature( "F_ALPHA_TEST", 1 );
			fallback.Set( "g_flAlphaTestReference", 0.33f );
		}
		if ( graph.TwoSided )
			fallback.SetFeature( "F_RENDER_BACKFACES", 1 );

		return fallback;
	}

	/// <summary>
	/// A terrain tile's material: runtime-compiled <c>levels\prolog_village\terrain_material.w2mg</c> (tag <c>0x2105</c>) with
	/// <c>g_tControl</c>, <c>g_tMacro</c>, <c>g_t_diffuse0..14</c>, <c>g_t_normal0..14</c>, and <c>g_vTw3_cb6[64]</c>
	/// (2 float4 rows per compact ground slot: <c>cb6[slot*2]</c> = slope/flatten/normalBlend, <c>cb6[slot*2+1]</c> = specular/roughness/rim).
	/// Falls back to runtime-compiled <c>pbr_std.w2mg</c> (<c>0x25</c>) with the macro map when ground arrays are absent.
	/// </summary>
	public static async Task<Material> CreateTerrainAsync( Witcher3Mount host, string name, Texture macro, Texture control, int controlRes, string? groundArray, int groundSlices, string? normalArray, int normalSlices, IReadOnlyList<float[]> textureParams, int[] usedIds )
	{
		_ = controlRes;
		Shader? terrainShader = groundArray is not null && !Witcher3Mount.Switch( "stockshader" )
			? await host.ShaderBridge.GetGraphShaderAsync( @"levels\prolog_village\terrain_material.w2mg", 0x2105u )
			: null;

		if ( !ThreadSafe.IsMainThread )
			await GameTask.MainThread();

		if ( terrainShader is { IsValid: true } && CreateMaterial( name, terrainShader ) is { } material )
		{
			material.Set( "g_tControl", control );
			material.Set( "g_tMacro", macro );

			var greyGround = Solid( (128, 128, 128, 255) );
			var flatGroundNormal = Solid( (128, 128, 255, 128) );
			var cb6 = new Vector4[64];
			for ( var slot = 0; slot < TerrainTileLoader.MaxTileGrounds; slot++ )
			{
				var id = slot < usedIds.Length ? usedIds[slot] : -1;
				var p = id >= 0 && id < textureParams.Count ? textureParams[id] : [0.25f, 0f, 1f, 0f, 35f / 255f, 0.5f, 1f, 0f];
				cb6[slot * 2] = new Vector4( p[0], p[1], p[2], p[3] );
				cb6[slot * 2 + 1] = new Vector4( p[4], p[5], p[6], p[7] );

				var ground = id >= 0 && id < groundSlices ? Load( $"{groundArray}.slice{id}" ) : null;
				material.Set( $"g_t_diffuse{slot}", ground ?? greyGround );
				var nrm = id >= 0 && id < normalSlices && normalArray is not null ? Load( $"{normalArray}.slice{id}" ) : null;
				material.Set( $"g_t_normal{slot}", nrm ?? flatGroundNormal );
			}

			material.Attributes.SetData( "g_vTw3_cb6", cb6 );
			return material;
		}

		// Fallback: macro map on runtime-compiled pbr_std.w2mg (0x25), or stock complex.shader.
		var pbrShader = Witcher3Mount.Switch( "stockshader" ) ? null : await host.ShaderBridge.GetFallbackPbrShaderAsync();
		if ( !ThreadSafe.IsMainThread )
			await GameTask.MainThread();

		if ( pbrShader is { IsValid: true } && CreateMaterial( name, pbrShader ) is { } pbrMat )
		{
			pbrMat.Set( "g_t_Diffuse", macro );
			pbrMat.Set( "g_t_Normal", FlatNormal );
			pbrMat.Set( "g_fl_VarianceOffset", 1f );
			pbrMat.Set( "g_fl_wetness_switch", 0f );
			pbrMat.Set( "g_v_VarianceColor", new Vector4( 0.5f, 0.5f, 0.5f, 1f ) );
			return pbrMat;
		}

		var fallback = Material.Create( name, "shaders/complex.shader" );
		fallback.Set( "g_tColor", macro );
		fallback.Set( "g_tNormal", FlatNormal );
		fallback.Set( "Roughness", 0.8f );
		fallback.Set( "Metalness", 0f );
		fallback.Set( "g_tAmbientOcclusion", Texture.White );
		return fallback;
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

	/// <summary>Collects the parameters of the chain (texture handles into Textures, floats, vectors and colours, a child's value winning over its base material's), enableMask and the graph the chain ends in (.w2mi chains, depth-limited).</summary>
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
			else if ( p.Value is Cr2wStruct { } vector && p.TypeName == "Vector" )
			{
				double Component( string n ) => (vector.Get( n ) as Cr2wScalar)?.Real ?? 0;
				traits.Vectors.TryAdd( p.Name, (Component( "X" ), Component( "Y" ), Component( "Z" ), Component( "W" )) );
			}
			else if ( p.Value is Cr2wStruct { } colour && p.TypeName == "Color" )
			{
				byte Channel( string n ) => (byte)Math.Clamp( (colour.Get( n ) as Cr2wScalar)?.Integer ?? 255, 0, 255 );
				traits.Colors.TryAdd( p.Name, (Channel( "Red" ), Channel( "Green" ), Channel( "Blue" ), Channel( "Alpha" )) );
			}

			if ( p.Value is not Cr2wScalar { Integer: < 0 } handle || !p.TypeName.StartsWith( "handle:", StringComparison.Ordinal ) )
				continue;

			var texture = owner.Imports[(int)-handle.Integer - 1].Path;
			traits.Textures.TryAdd( p.Name, texture );
			if ( p.Name == "Diffuse" ) traits.Diffuse ??= texture;
			else if ( p.Name == "Normal" ) traits.Normal ??= texture;
			else if ( p.Name == "DetailNormal" ) traits.DetailNormal ??= texture;
		}

		if ( properties.Get( "enableMask" ) is Cr2wScalar mask )
			traits.EnableMask ??= mask.Integer != 0;

		if ( properties.Get( "baseMaterial" ) is Cr2wScalar { Integer: < 0 } baseRef )
			Resolve( host, owner, new MaterialRef( -1, owner.Imports[(int)-baseRef.Integer - 1].Path ), traits, depth + 1 );
	}
}
