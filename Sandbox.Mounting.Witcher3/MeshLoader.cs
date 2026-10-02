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

		foreach ( var lod in lods )
		{
			foreach ( var chunk in real.Where( c => (c.LodMask & (1 << lod)) != 0 ) )
			{
				if ( !engineMeshes.TryGetValue( chunk, out var engineMesh ) )
				{
					var geometry = mesh.Decode( chunk, buffer );
					var vertices = new Vertex[geometry.Positions.Length];
					for ( var i = 0; i < vertices.Length; i++ )
					{
						var t = ConvertDirection( geometry.Tangents[i] );
						vertices[i] = new Vertex( Convert( geometry.Positions[i] ), ConvertDirection( geometry.Normals[i] ), t, new Vector4( geometry.Uvs[i].X, geometry.Uvs[i].Y, 0, 0 ) );
					}

					if ( !materials.TryGetValue( chunk.MaterialId, out var material ) )
						materials[chunk.MaterialId] = material = MeshMaterials.Create( Host, mesh, chunk.MaterialId, $"{(Path.EndsWith( ".vmdl" ) ? Path[..^5] : Path)}_{chunk.MaterialId}.vmat" );

					// Measured: RED triangles are clockwise seen from the front, and the engine culls them as back faces, so swap two indices of every triangle.
					var indices = geometry.Indices;
					for ( var t = 0; t + 2 < indices.Length; t += 3 )
						(indices[t + 1], indices[t + 2]) = (indices[t + 2], indices[t + 1]);

					engineMesh = new Mesh( material );
					engineMesh.CreateVertexBuffer( vertices.Length, vertices.AsSpan() );
					engineMesh.CreateIndexBuffer( geometry.Indices.Length, geometry.Indices.AsSpan() );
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

/// <summary>Maps a Witcher 3 material instance (Diffuse/Normal texture handles) onto the engine's stock complex shader.</summary>
static class MeshMaterials
{
	static readonly Sandbox.Diagnostics.Logger Log = new( "witcher3" );

	public static Material Create( Witcher3Mount host, W2Mesh mesh, int materialId, string name )
	{
		string? diffuse = null, normal = null;
		if ( materialId < mesh.Materials.Count )
			Resolve( host, mesh.File, mesh.Materials[materialId], ref diffuse, ref normal, 0 );

		var material = Material.Create( name, "shaders/complex.shader" );
		material.Set( "Roughness", 0.8f );
		material.Set( "Metalness", 0f );
		material.Set( "g_tColor", Texture.White );

		if ( diffuse is not null && Load( diffuse ) is { } color )
			material.Set( "g_tColor", color );
		if ( normal is not null && Load( normal ) is { } n )
			material.Set( "g_tNormal", n );

		return material;
	}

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

	/// <summary>Collects Diffuse and Normal, a child's value winning over its base material's (.w2mi chains, depth-limited).</summary>
	static void Resolve( Witcher3Mount host, Cr2wFile file, MaterialRef reference, ref string? diffuse, ref string? normal, int depth )
	{
		if ( depth > 4 )
			return;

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
			if ( p.Value is not Cr2wScalar { Integer: < 0 } handle || !p.TypeName.StartsWith( "handle:", StringComparison.Ordinal ) )
				continue;

			var texture = owner.Imports[(int)-handle.Integer - 1].Path;
			if ( p.Name == "Diffuse" ) diffuse ??= texture;
			else if ( p.Name == "Normal" ) normal ??= texture;
		}

		if ( properties.Get( "baseMaterial" ) is Cr2wScalar { Integer: < 0 } baseRef )
			Resolve( host, owner, new MaterialRef( -1, owner.Imports[(int)-baseRef.Integer - 1].Path ), ref diffuse, ref normal, depth + 1 );
	}
}
