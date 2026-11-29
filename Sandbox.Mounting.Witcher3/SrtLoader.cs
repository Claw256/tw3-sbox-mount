using Tw3.Archive;
using Tw3.Formats;

namespace Sandbox.Mounting.Witcher3;

/// <summary>Registers every SpeedTree tree (<c>.srt</c>) as a lazily built model, <c>mount://witcher3/&lt;path&gt;.srt.vmdl</c> (docs\SPEEDTREE.md "Mount loader").</summary>
static class SrtModels
{
	static readonly Sandbox.Diagnostics.Logger Log = new( "witcher3" );

	/// <summary>Reads only the bundle table of contents.</summary>
	public static void Register( MountContext context, BundleIndex index )
	{
		var trees = 0;
		foreach ( var (path, file) in index.Files )
		{
			if ( !path.EndsWith( ".srt", StringComparison.OrdinalIgnoreCase ) )
				continue;

			context.Add( ResourceType.Model, path, new SrtLoader( file ) { Flags = ResourceFlags.DeveloperOnly } );
			trees++;
		}

		Log.Info( $"Registered {trees} .srt SpeedTree models" );
	}
}

/// <summary>
/// Builds a SpeedTree tree (<see cref="SrtMeshBuild"/>) into an engine Model: every LOD of the file as a model LOD, one material per distinct (diffuse, normal, leaf) on the mount shader
/// tw3_standard with the texture.cache textures <c>&lt;srt folder&gt;/&lt;name&gt;.dds</c>, alpha test and two-sided for leaf parts, the tree's collision capsules and spheres, and bounds.
/// Debug switches (%TEMP%\tw3_groups.txt): <c>nosrtcards</c> leaves leaf cards collapsed (invisible), <c>srtcrosscards</c> adds a second card plane turned 90 degrees,
/// <c>srtswapwinding</c> flips every triangle, <c>srtnoalphatest</c>, <c>srtcutoff=N</c> (alpha cutoff in percent, default 33), <c>nosrtcollision</c>, <c>onelod</c>, <c>notex</c>.
/// </summary>
class SrtLoader( BundleEntry file ) : ResourceLoader<Witcher3Mount>
{
	static Vector3 ConvertDirection( System.Numerics.Vector3 v ) => new( v.Y, -v.X, v.Z );

	static Texture? flatNormal;

	/// <summary>A 1x1 normal map pointing straight out (an unset g_tNormal draws the engine's error checkerboard). Created on first use, on the main thread.</summary>
	static Texture FlatNormal => flatNormal is { } t && t.IsValid() ? t : flatNormal = Texture.Create( 1, 1, ImageFormat.RGBA8888 ).WithData( new byte[] { 128, 128, 255, 255 } ).WithMips( 1 ).WithStaticUsage().Finish();

	static HashSet<string>? texturePaths;

	/// <summary>The registered texture.cache path with its own spelling (the SpeedTree names can differ in case; the lookup ignores case), or null.</summary>
	string? RegisteredTexture( string depotPath )
	{
		texturePaths ??= new HashSet<string>( Host.Textures.Paths, StringComparer.OrdinalIgnoreCase );
		return texturePaths.TryGetValue( BundleIndex.NormalizePath( depotPath ), out var actual ) ? actual : null;
	}

	Texture? LoadTexture( string? depotPath )
	{
		if ( depotPath is null || Witcher3Mount.Switch( "notex" ) )
			return null;

		var path = RegisteredTexture( depotPath );
		if ( path is null )
		{
			Log.Warning( $"witcher3: {Path}: texture {depotPath} is not in texture.cache" );
			return null;
		}

		try
		{
			var texture = Texture.Load( $"mount://witcher3/{path}.vtex" );
			if ( texture is not null && texture.IsValid() )
				return texture;
		}
		catch ( Exception ex )
		{
			Log.Warning( $"witcher3: texture {path}: {ex.Message}" );
		}

		return null;
	}

	Material CreateMaterial( string name, Shader? pbrShader, string? diffusePath, string? normalPath, bool leaf )
	{
		Material? material = null;
		if ( pbrShader is { IsValid: true } )
		{
			try
			{
				material = Material.Create( name, pbrShader );
			}
			catch ( Exception ex )
			{
				Log.Warning( $"witcher3: shader pbr_std for {name}: {ex.Message}" );
			}
		}

		var usePbr = material is not null && material.IsValid();
		if ( !usePbr )
			material = Material.Create( name, "shaders/complex.shader" );

		var m = material!;
		if ( usePbr )
		{
			m.Set( "g_t_Diffuse", LoadTexture( diffusePath ) ?? Texture.White );
			m.Set( "g_t_Normal", LoadTexture( normalPath ) ?? FlatNormal );
			m.Set( "g_fl_VarianceOffset", 1f );
			m.Set( "g_fl_wetness_switch", 0f );
			m.Set( "g_v_VarianceColor", new Vector4( 0.5f, 0.5f, 0.5f, 1f ) );
			m.Set( "g_fl_VertexAoStrength", 1f );
		}
		else
		{
			m.Set( "g_tColor", LoadTexture( diffusePath ) ?? Texture.White );
			m.Set( "g_tNormal", LoadTexture( normalPath ) ?? FlatNormal );
			m.Set( "Roughness", 0.8f );
			m.Set( "Metalness", 0f );
			m.Set( "g_tAmbientOcclusion", Texture.White );
		}

		if ( leaf )
		{
			if ( !Witcher3Mount.Switch( "srtnoalphatest" ) )
			{
				m.SetFeature( "F_ALPHA_TEST", 1 );
				if ( !usePbr )
				{
					var cutoff = (Witcher3Mount.SwitchValue( "srtcutoff" ) ?? 33) / 100f;
					m.Set( "g_flAlphaTestReference", cutoff );
				}
			}

			m.SetFeature( "F_RENDER_BACKFACES", 1 );
		}

		return m;
	}

	protected override async Task<object> LoadAsync()
	{
		Witcher3Mount.Trace( "srt", Path );
		var pbrShader = Witcher3Mount.Switch( "stockshader" ) ? null : await Host.ShaderBridge.GetFallbackPbrShaderAsync();
		if ( !ThreadSafe.IsMainThread )
			await GameTask.MainThread();

		var srtPath = BundleIndex.NormalizePath( file.Name );
		var geometry = SrtTree.Parse( file.Bundle.Read( file ) ).ReadGeometry();
		var cards = Witcher3Mount.Switch( "nosrtcards" ) ? SrtCardMode.Collapsed : Witcher3Mount.Switch( "srtplanecards" ) ? SrtCardMode.Plane : SrtCardMode.Cross;
		var tree = SrtMeshBuild.Build( geometry, srtPath, cards );
		var lodCount = Witcher3Mount.Switch( "onelod" ) ? 1 : tree.LodCount;
		var swap = Witcher3Mount.Switch( "srtswapwinding" );

		var builder = Model.Builder.WithName( Path );
		var baseName = Path.EndsWith( ".vmdl" ) ? Path[..^5] : Path;
		var materials = new Dictionary<(string?, string?, bool), Material>();
		var low = new Vector3( float.MaxValue );
		var high = new Vector3( float.MinValue );

		foreach ( var part in tree.Parts )
		{
			if ( part.Lod >= lodCount )
				continue;

			var diffuse = tree.Diffuse[part.RenderState];
			var normal = tree.Normal[part.RenderState];
			if ( !materials.TryGetValue( (diffuse, normal, part.Leaf), out var material ) )
				materials[(diffuse, normal, part.Leaf)] = material = CreateMaterial( $"{baseName}_{materials.Count}.vmat", pbrShader, diffuse, normal, part.Leaf );

			var vertices = new Vertex[part.Positions.Length];
			var partLow = new Vector3( float.MaxValue );
			var partHigh = new Vector3( float.MinValue );
			for ( var i = 0; i < vertices.Length; i++ )
			{
				var t = ConvertDirection( part.Tangents[i] );
				vertices[i] = new Vertex( MeshLoader.Convert( part.Positions[i] ), ConvertDirection( part.Normals[i] ), t, new Vector4( part.Uvs[i].X, part.Uvs[i].Y, 0, 0 ) );
				vertices[i].Tangent = new Vector4( t.x, t.y, t.z, part.TangentSigns[i] );
				if ( part.AmbientOcclusion is not null )
				{
					var aoByte = (byte)Math.Clamp( (int)MathF.Round( part.AmbientOcclusion[i] * 255f ), 0, 255 );
					vertices[i].Color = new Color32( aoByte, aoByte, aoByte, 255 );
				}
				partLow = Vector3.Min( partLow, vertices[i].Position );
				partHigh = Vector3.Max( partHigh, vertices[i].Position );
			}

			// SpeedTree triangles are counter-clockwise around the outward normal (docs\SPEEDTREE.md), which the engine draws as front faces (TerrainLoader: no swap); the axis change is a rotation.
			var indices = part.Indices;
			if ( swap )
			{
				indices = (int[])indices.Clone();
				for ( var t = 0; t + 2 < indices.Length; t += 3 )
					(indices[t + 1], indices[t + 2]) = (indices[t + 2], indices[t + 1]);
			}

			var mesh = new Mesh( material );
			mesh.CreateVertexBuffer( vertices.Length, vertices.AsSpan() );
			mesh.CreateIndexBuffer( indices.Length, indices.AsSpan() );
			// CreateVertexBuffer does not compute bounds, and a mesh left at default bounds is culled as a point at the model origin (ENGINE_NOTES).
			mesh.Bounds = new BBox( partLow, partHigh );
			builder.AddMesh( mesh, part.Lod );
			low = Vector3.Min( low, partLow );
			high = Vector3.Max( high, partHigh );
		}

		// The file's distances (metres) spread over its LODs (SrtMeshBuild.Build, assumed). The engine picks LODs by screen size anyway (ENGINE_NOTES).
		for ( var lod = 1; lod < lodCount; lod++ )
			builder.WithLodDistance( lod, tree.LodStart[lod] * MeshLoader.MetresToInches );

		// The tree's own collision objects: capsules, spheres where both centres coincide. Same conversion as the render vertices.
		var shapes = 0;
		if ( !Witcher3Mount.Switch( "nocollision" ) && !Witcher3Mount.Switch( "nosrtcollision" ) )
		{
			foreach ( var c in tree.Collision )
			{
				if ( !(c.Radius > 0) )
					continue;

				var a = MeshLoader.Convert( c.Center1 );
				var b = MeshLoader.Convert( c.Center2 );
				var radius = c.Radius * MeshLoader.MetresToInches;
				if ( (c.Center1 - c.Center2).Length() < 1e-4f )
					builder.AddCollisionSphere( radius, a );
				else
					builder.AddCollisionCapsule( a, b, radius );
				shapes++;
			}
		}

		if ( low.x > high.x )
		{
			low = MeshLoader.Convert( geometry.BoundsMin );
			high = MeshLoader.Convert( geometry.BoundsMax );
		}

		var bounds = new BBox( Vector3.Min( low, high ), Vector3.Max( low, high ) );
		builder.WithViewBounds( bounds ).WithHullBounds( bounds );
		Witcher3Mount.Trace( "srt", $"{Path}: {tree.Parts.Count( p => p.Lod < lodCount )} parts in {lodCount} LODs, {materials.Count} materials, {shapes} collision shapes, cards {cards}" );
		return builder.Create();
	}
}
