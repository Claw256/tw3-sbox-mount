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
						vertices[i] = new Vertex( Convert( geometry.Positions[i] ), ConvertDirection( geometry.Normals[i] ), t, new Vector4( geometry.Uvs[i].X, geometry.Uvs[i].Y, 0, 0 ) );
						// The Vertex constructor gives every vertex a bitangent sign of -1; vertices on a mirrored UV island carry +1 in the data (W2Mesh TangentSigns).
						if ( useTangentSigns )
							vertices[i].Tangent = new Vector4( t.x, t.y, t.z, geometry.TangentSigns![i] );
						low = Vector3.Min( low, vertices[i].Position );
						high = Vector3.Max( high, vertices[i].Position );
					}

					if ( !materials.TryGetValue( chunk.MaterialId, out var material ) )
						materials[chunk.MaterialId] = material = MeshMaterials.Create( Host, mesh, chunk.MaterialId, $"{(Path.EndsWith( ".vmdl" ) ? Path[..^5] : Path)}_{chunk.MaterialId}.vmat" );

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

							skinned[i] = new SkinnedVertex { Position = vertices[i].Position, Normal = vertices[i].Normal, Tangent = new Vector4( ConvertDirection( geometry.Tangents[i] ), useTangentSigns ? geometry.TangentSigns![i] : 1 ), TexCoord = new Vector2( geometry.Uvs[i].X, geometry.Uvs[i].Y ), BlendIndices = new Color32( ids[0], ids[1], ids[2], ids[3] ), BlendWeights = PackWeights( boneWeights.AsSpan( i * 4, 4 ) ) };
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

	/// <summary>
	/// The generated shader registry (docs\SHADERGEN_REGISTRY.md): tw3_gen_registry.txt, tab separated, one line per (graph, flags) with the generated shader names. The maskShader column is
	/// not read: the mask expression is folded into the colour shader behind F_ALPHA_TEST. Read on first use; no file means every material stays on tw3_standard.
	/// </summary>
	static Dictionary<(string Graph, string Flags), string>? generatedRegistry;
	static long generatedRegistryNextTry;
	static bool generatedRegistryWarned;
	static readonly object generatedRegistryLock = new();

	/// <summary>The registry, read on the first call. A missing or unreadable file is not cached: the next call after 15 s tries again (a registry deployed after the editor started is picked up); the warning is logged once.</summary>
	static Dictionary<(string Graph, string Flags), string> GeneratedRegistry
	{
		get
		{
			lock ( generatedRegistryLock )
			{
				if ( generatedRegistry is not null )
					return generatedRegistry;

				if ( Environment.TickCount64 < generatedRegistryNextTry )
					return EmptyRegistry;

				generatedRegistry = ReadGeneratedRegistry();
				if ( generatedRegistry is null )
					generatedRegistryNextTry = Environment.TickCount64 + 15000;

				return generatedRegistry ?? EmptyRegistry;
			}
		}
	}

	static readonly Dictionary<(string Graph, string Flags), string> EmptyRegistry = new();

	/// <summary>Null when no registry file could be read.</summary>
	static Dictionary<(string Graph, string Flags), string>? ReadGeneratedRegistry()
	{
		var registry = new Dictionary<(string Graph, string Flags), string>();

		void WarnOnce( string message )
		{
			if ( generatedRegistryWarned )
				return;

			generatedRegistryWarned = true;
			Log.Warning( message );
		}

		void Parse( string text )
		{
			foreach ( var line in text.Split( '\n' ) )
			{
				var fields = line.TrimEnd( '\r' ).Split( '\t' );
				if ( fields.Length < 3 || fields[0].Length == 0 || fields[0][0] == '#' || fields[1].Length != 4 || fields[2].Length == 0 )
					continue;

				registry[(fields[0], fields[1])] = fields[2];
			}
		}

		// Shipped next to the generated shaders (docs\SHADERGEN_REGISTRY.md). Check mounted content first ("shaders/tw3_gen_registry.txt"),
		// then deployed copies on disk (guarding against empty Assembly.Location when the mount DLL is loaded from memory), then the embedded resource.
		try
		{
			const string mounted = "shaders/tw3_gen_registry.txt";
			if ( Sandbox.FileSystem.Mounted is { } files && files.FileExists( mounted ) )
			{
				Parse( files.ReadAllText( mounted ) );
				Log.Info( $"witcher3: generated shader registry: {registry.Count} entries from {mounted}" );
				return registry;
			}
		}
		catch ( Exception ex )
		{
			WarnOnce( $"witcher3: generated shader registry: {ex.Message}" );
		}

		try
		{
			var candidates = new List<string>();
			var assemblyLocation = typeof( MeshMaterials ).Assembly.Location;
			if ( !string.IsNullOrEmpty( assemblyLocation ) && System.IO.Path.GetDirectoryName( assemblyLocation ) is { } assemblyDir )
				candidates.Add( System.IO.Path.Combine( assemblyDir, "Assets", "shaders", "tw3_gen_registry.txt" ) );

			candidates.Add( System.IO.Path.Combine( Environment.CurrentDirectory, "mounts", "Witcher3", "Assets", "shaders", "tw3_gen_registry.txt" ) );
			candidates.Add( System.IO.Path.GetFullPath( System.IO.Path.Combine( AppContext.BaseDirectory, "..", "..", "mounts", "Witcher3", "Assets", "shaders", "tw3_gen_registry.txt" ) ) );

			foreach ( var deployed in candidates )
			{
				if ( File.Exists( deployed ) )
				{
					Parse( File.ReadAllText( deployed ) );
					Log.Info( $"witcher3: generated shader registry: {registry.Count} entries from {deployed}" );
					return registry;
				}
			}
		}
		catch ( Exception ex )
		{
			WarnOnce( $"witcher3: generated shader registry: {ex.Message}" );
		}

		try
		{
			using var stream = typeof( MeshMaterials ).Assembly.GetManifestResourceStream( "tw3_gen_registry.txt" );
			if ( stream is not null )
			{
				using var reader = new StreamReader( stream );
				Parse( reader.ReadToEnd() );
				Log.Info( $"witcher3: generated shader registry: {registry.Count} entries from embedded resource" );
				return registry;
			}

			WarnOnce( "witcher3: generated shader registry: no tw3_gen_registry.txt in mounted content, deployed mount folder, or embedded resource; materials stay on tw3_standard" );
		}
		catch ( Exception ex )
		{
			WarnOnce( $"witcher3: generated shader registry: {ex.Message}" );
		}

		return null;
	}

	/// <summary>The four flag characters of a material variant in the registry (docs\SHADERGEN_REGISTRY.md): A = F_ALPHA_TEST, T = F_TRANSLUCENT, D = F_ADDITIVE_BLEND, B = F_RENDER_BACKFACES.</summary>
	static string RegistryFlags( bool alphaTest, string blendMode, bool twoSided ) =>
		$"{( alphaTest ? 'A' : '-' )}{( blendMode is "RBM_AlphaBlend" or "RBM_Addtive" ? 'T' : '-' )}{( blendMode == "RBM_Addtive" ? 'D' : '-' )}{( twoSided ? 'B' : '-' )}";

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
		foreach ( var name in traits.Textures.Keys.Concat( new[] { "Diffuse", "Normal" } ).Distinct( StringComparer.OrdinalIgnoreCase ) )
		{
			var texture = traits.Textures.TryGetValue( name, out var path ) ? Load( path ) : null;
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

	public static Material Create( Witcher3Mount host, W2Mesh mesh, int materialId, string name )
	{
		var traits = new Traits();
		if ( materialId < mesh.Materials.Count )
			Resolve( host, mesh.File, mesh.Materials[materialId], traits, 0 );

		var graph = traits.GraphPath is { } graphPath ? ReadGraph( host, graphPath ) : new GraphFlags( false, false, false, "" );
		// The flowing river graph (sortGroup RSG_WaterBlend, no blendMode in the file): its pixel shader outputs a noise-driven alpha, so it is a blended water surface although the graph's blend mode reads as opaque.
		var isFlowWater = traits.GraphPath?.Replace( (char)92, '/' ).EndsWith( "fx/environment/rivers/water_shader_flow.w2mg", StringComparison.OrdinalIgnoreCase ) == true;
		// An instance's enableMask turns alpha testing on where the graph lets it; a graph can also be masked outright.
		var alphaTest = graph.Masked || (graph.CanOverrideMasked && traits.EnableMask == true);

		// A generated shader for this material's (graph, flags) when the registry has one (docs\SHADERGEN_REGISTRY.md): created on the generated shader and every input bound below by its
		// declared name. A registry miss, a shader that did not compile or a null material falls through to the mount's own shader exactly as before.
		if ( !Witcher3Mount.Switch( "stockshader" ) && !Witcher3Mount.Switch( "nogen" ) && !isFlowWater && traits.GraphPath is { } generatedGraph
			&& GeneratedRegistry.TryGetValue( (BundleIndex.NormalizePath( generatedGraph ).ToLowerInvariant(), RegistryFlags( alphaTest, graph.BlendMode, graph.TwoSided )), out var generatedShader )
			&& CreateMaterial( name, $"shaders/{generatedShader}.shader" ) is { } generated )
		{
			if ( alphaTest )
				generated.SetFeature( "F_ALPHA_TEST", 1 );
			if ( graph.BlendMode is "RBM_AlphaBlend" or "RBM_Addtive" )
				generated.SetFeature( "F_TRANSLUCENT", 1 );
			if ( graph.BlendMode == "RBM_Addtive" )
				generated.SetFeature( "F_ADDITIVE_BLEND", 1 );
			if ( graph.TwoSided )
				generated.SetFeature( "F_RENDER_BACKFACES", 1 );

			BindGeneratedInputs( generated, traits, graph );
			return generated;
		}

		// The mount's own shader (diffuse, normal, alpha test, two-sided); the stock complex shader if it did not load.
		var material = Witcher3Mount.Switch( "stockshader" ) ? null : CreateMaterial( name, "shaders/tw3_standard.shader" );
		var custom = material is not null;
		material ??= Material.Create( name, "shaders/complex.shader" );

		material.Set( "g_tColor", Texture.White );
		material.Set( "g_tNormal", FlatNormal );
		if ( custom )
			// Until a normal map is bound below, keep the old flat look (gloss would come from the default normal's alpha).
			material.Set( "g_flRoughness", 0.8f );
		if ( !custom )
		{
			material.Set( "Roughness", 0.8f );
			material.Set( "Metalness", 0f );
			// An unset g_tAmbientOcclusion makes the stock shader read the engine's black and purple error checkerboard as an occlusion mask: dark chessboard squares across every surface.
			material.Set( "g_tAmbientOcclusion", Texture.White );
		}

		if ( alphaTest )
		{
			material.SetFeature( "F_ALPHA_TEST", 1 );

			// Alpha-test cutoff as the game's masked pixel shaders trace (docs/SHADER_FORMULAS.md section 1.3): 0.33 for the pbr_std family, 0.7 for the tint_mask / colorshift family,
			// sat( Diffuse.a + MaskAdd ) < 0.17 for hair_simple (so the cutoff shifts by -MaskAdd) and 0.2 for ghost_under.
			var maskPath = traits.GraphPath?.Replace( (char)92, '/' ) ?? "";
			var cutoff = 0.33f;
			if ( maskPath.Contains( "tint_mask", StringComparison.OrdinalIgnoreCase ) || maskPath.Contains( "colorshift", StringComparison.OrdinalIgnoreCase ) || maskPath.Contains( "pbr_bob_pattern2", StringComparison.OrdinalIgnoreCase ) )
				cutoff = 0.7f;
			else if ( maskPath.Contains( "hair_simple", StringComparison.OrdinalIgnoreCase ) )
			{
				var add = traits.Scalars.TryGetValue( "MaskAdd", out var ma ) ? ma : graph.Defaults.TryGetValue( "MaskAdd", out ma ) ? ma : 0;
				cutoff = 0.17f - (float)add;
			}
			else if ( maskPath.Contains( "ghost_under", StringComparison.OrdinalIgnoreCase ) )
				cutoff = 0.2f;

			material.Set( "g_flAlphaCutoff", cutoff );
		}
		if ( graph.TwoSided )
			material.SetFeature( "F_RENDER_BACKFACES", 1 );

		// Graph blend modes: RBM_AlphaBlend (the engine's spelling) and RBM_Addtive (sic). Only the mount shader has the blend features.
		var blended = custom && ( graph.BlendMode is "RBM_AlphaBlend" or "RBM_Addtive" || isFlowWater );
		if ( blended )
		{
			material.SetFeature( "F_TRANSLUCENT", 1 );
			if ( graph.BlendMode == "RBM_Addtive" )
				material.SetFeature( "F_ADDITIVE_BLEND", 1 );
			if ( isFlowWater )
			{
				// alpha = noise * flowTexture * strengths (time-scrolled noise, not reproduced): a flat translucency instead.
				material.Set( "g_flOpacityScale", 0.75f );
				material.Set( "g_flDiffuseAlphaMix", 0f );
			}
			else if ( !ApplyOpacity( material, traits, graph, traits.GraphPath! ) )
			{
				material.Set( "g_flOpacityScale", GuessOpacity( traits, traits.Diffuse is not null ) );
				material.Set( "g_flDiffuseAlphaMix", traits.Diffuse is not null ? 1f : 0f );
			}
		}

		if ( !Witcher3Mount.Switch( "notex" ) && !Witcher3Mount.Switch( "nodiffuse" ) && traits.Diffuse is not null && Load( traits.Diffuse ) is { } color )
			material.Set( "g_tColor", color );
		else if ( blended )
		{
			// No diffuse texture: take the first colour parameter as a flat base colour.
			var coloured = false;
			foreach ( var colourName in new[] { "DeepColor", "color", "colour", "color_multiply" } )
				if ( traits.Colors.TryGetValue( colourName, out var c ) )
				{
					material.Set( "g_tColor", Solid( c ) );
					coloured = true;
					break;
				}

			// Flow water (water_shader_flow, not generated): with no colour of its own it takes the water graph default MudColorA (52, 51, 48), so it is not white.
			if ( !coloured && isFlowWater )
			{
				(byte R, byte G, byte B, byte A) mud = (52, 51, 48, 255);
				if ( !traits.Colors.TryGetValue( "MudColorA", out mud ) && !graph.Colors.TryGetValue( "MudColorA", out mud ) )
					mud = (52, 51, 48, 255);

				material.Set( "g_tColor", Solid( mud ) );
			}
		}

		// Normal map. Water (transparent_reflective) is generated, so this path is only its fallback.
		if ( !Witcher3Mount.Switch( "notex" ) && !Witcher3Mount.Switch( "nonormal" ) && traits.Normal is not null && Load( traits.Normal ) is { } n )
		{
			material.Set( "g_tNormal", n );
			// With a real normal map the gloss is its alpha channel, as the game's pbr_std reads it (docs/SHADER_FORMULAS.md section 2): roughness = 1 - gloss [assumed mapping, tuned by eye].
			if ( custom )
				material.Set( "g_flRoughness", -1f );
		}

		// Detail normal (graph pbr_det): a tiled second normal map and a brightness detail, faded out beyond DetailRange metres. DetailPower comes from the instance (the graph's default is 0).
		// Without it the faces whose UVs cover only a small patch of the texture (the fountain's plaster spikes) show the base texture magnified and bare.
		if ( custom && !Witcher3Mount.Switch( "nodetail" ) && traits.DetailNormal is not null && Load( traits.DetailNormal ) is { } detail )
		{
			double Scalar( string n, double fallback ) => traits.Scalars.TryGetValue( n, out var v ) ? v : graph.Defaults.TryGetValue( n, out v ) ? v : fallback;
			var power = Scalar( "DetailPower", 0 );
			if ( power > 0 )
			{
				var tile = traits.Vectors.TryGetValue( "DetailTile", out var t ) ? (t.X, t.Y) : (5.0, 5.0);
				material.Set( "g_tDetailNormal", detail );
				material.Set( "g_flDetailPower", (float)power );
				material.Set( "g_flDetailAlbedoPower", (float)Scalar( "DetailAlbedoPower", 2 ) );
				material.Set( "g_vDetailTile", new Vector2( (float)tile.Item1, (float)tile.Item2 ) );
				material.Set( "g_flDetailRotation", (float)Scalar( "DetailRotation", 0 ) );
				material.Set( "g_flDetailRange", (float)Scalar( "DetailRange", 5 ) );
			}
		}

		// Colour variance: only for the two graphs whose pixel shaders were read (pbr_std, pbr_det). VarianceOffset and VarianceColor come from the instance, else the graph's
		// defaults (offset 0, colour 128,128,128). Other graphs may have the same parameters but their shaders were not decoded, so they are left alone.
		if ( custom && !Witcher3Mount.Switch( "novariance" ) && traits.GraphPath?.Replace( '\\', '/' ) is { } varianceGraph
			&& (varianceGraph.EndsWith( "engine/materials/graphs/pbr_std.w2mg", StringComparison.OrdinalIgnoreCase ) || varianceGraph.EndsWith( "engine/materials/graphs/pbr_det.w2mg", StringComparison.OrdinalIgnoreCase )) )
		{
			var offset = traits.Scalars.TryGetValue( "VarianceOffset", out var instanceOffset ) ? instanceOffset : graph.Defaults.TryGetValue( "VarianceOffset", out instanceOffset ) ? instanceOffset : 0;
			(byte R, byte G, byte B, byte A) tint = (128, 128, 128, 255);
			if ( !traits.Colors.TryGetValue( "VarianceColor", out tint ) && !graph.Colors.TryGetValue( "VarianceColor", out tint ) )
				tint = (128, 128, 128, 255);

			material.Set( "g_flVarianceOffset", (float)offset );
			material.Set( "g_vVarianceColor", new Vector3( tint.R / 255f, tint.G / 255f, tint.B / 255f ) );
		}

		return material;
	}

	/// <summary>A plain opaque material on the mount shader with one diffuse texture (terrain tiles).</summary>
	public static Material CreateTerrain( string name, Texture diffuse )
	{
		var material = CreateMaterial( name, "shaders/tw3_standard.shader" ) ?? Material.Create( name, "shaders/complex.shader" );
		material.Set( "g_tColor", diffuse );
		material.Set( "g_tNormal", FlatNormal );
		material.Set( "g_flRoughness", 0.8f );
		return material;
	}

	/// <summary>
	/// A terrain tile's material: the mount's terrain shader with the tile's control map, its macro colour map and the world's ground diffuse and normal arrays, one 2D texture per slice
	/// (<c>&lt;array&gt;.slice&lt;n&gt;</c>, see ArraySliceLoader) bound as g_tGround0 ... g_tGround14 and g_tNrm0 ... g_tNrm14 in the tile's compact id order (<paramref name="usedIds"/>: original ground id per slot). The per-slot constants (val, val2) come from the world's
	/// textureParams (their meaning is read from the game's terrain pixel shader, docs/SHADER_FORMULAS.md section 8). Falls back to the macro map on the plain shader without ground textures.
	/// </summary>
	public static Material CreateTerrain( string name, Texture macro, Texture control, int controlRes, string? groundArray, int groundSlices, string? normalArray, int normalSlices, IReadOnlyList<float[]> textureParams, int[] usedIds )
	{
		var material = groundArray is not null ? CreateMaterial( name, "shaders/tw3_terrain.shader" ) : null;
		if ( material is null )
			return CreateTerrain( name, macro );

		material.Set( "g_tControl", control );
		material.Set( "g_tMacro", macro );
		material.Set( "g_flControlRes", (float)controlRes );
		// Per-slot constants as the game's terrain pixel shader reads them: val = (slope softness, flatten, normal blend, -) and val2 = (specular colour, 0.5 + RSpecBase / 3, RSpecScale, rim strength)
		// of each ground texture (docs/SHADER_FORMULAS.md section 8). Defaults match the material graph defaults where they are known.
		// Compact slot k holds the tile's k-th ground id (TerrainTileLoader.ReadControl). All 15 inputs of each kind are always bound (an unset texture input draws the error checkerboard
		// and the old 64-input material crashed the engine): slots from K on get a 1x1 grey diffuse and a flat normal and are never selected by the control map.
		var greyGround = Solid( (128, 128, 128, 255) );
		var flatGroundNormal = Solid( (128, 128, 255, 128) );
		for ( var slot = 0; slot < TerrainTileLoader.MaxTileGrounds; slot++ )
		{
			var id = slot < usedIds.Length ? usedIds[slot] : -1;
			var p = id >= 0 && id < textureParams.Count ? textureParams[id] : [0.25f, 0f, 1f, 0f, 35f / 255f, 0.5f, 1f, 0f];
			material.Set( $"g_vVal{slot}", new Vector4( p[0], p[1], p[2], 0 ) );
			material.Set( $"g_vValB{slot}", new Vector4( p[4], p[5], p[6], p[7] ) );

			var ground = id >= 0 && id < groundSlices ? Load( $"{groundArray}.slice{id}" ) : null;
			material.Set( $"g_tGround{slot}", ground ?? greyGround );
			var nrm = id >= 0 && id < normalSlices && normalArray is not null ? Load( $"{normalArray}.slice{id}" ) : null;
			material.Set( $"g_tNrm{slot}", nrm ?? flatGroundNormal );
		}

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
