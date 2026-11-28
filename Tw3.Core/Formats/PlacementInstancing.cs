using System.Text;
using System.Text.Json;
using Tw3.Archive;

namespace Tw3.Formats;

// Inside the namespace so they win over the engine's global types when this file is linked into the mount.
using Vector3 = System.Numerics.Vector3;
using Quaternion = System.Numerics.Quaternion;

/// <summary>LOD levels of a .w2mesh as the mount's MeshLoader builds them (shared so the instance data reports the same LODs).</summary>
public static class MeshLods
{
	/// <summary>Drawable chunks: those with UV and normal (not shadow-only) and vertices; a mesh that has only position-only chunks (shadow and collision proxies) uses those, one per distinct buffer range.</summary>
	public static List<MeshChunk> RealChunks( W2Mesh mesh )
	{
		var real = mesh.Chunks.Where( c => !c.IsShadowOnly && c.VertexCount > 0 ).ToList();
		if ( real.Count == 0 )
			real = mesh.Chunks.Where( c => c.VertexCount > 0 ).DistinctBy( c => (c.StreamOffsets[0], c.IndexByteOffset) ).ToList();
		return real;
	}

	/// <summary>
	/// The RED LOD bits that become engine LODs 0, 1, 2 ...: bit n of each chunk's mask is LOD n, the mesh declares <paramref name="declaredLods"/> (renderLODs); a mask bit beyond the declared
	/// LODs is ignored, and when no declared LOD has a chunk the lowest bit any chunk carries is used. <paramref name="oneLod"/> (the mount's <c>onelod</c> switch) keeps LOD 0 only.
	/// </summary>
	public static List<int> Levels( IReadOnlyList<MeshChunk> real, int declaredLods, bool oneLod )
	{
		var lodCount = oneLod ? 1 : Math.Max( 1, declaredLods );
		var lods = Enumerable.Range( 0, Math.Min( lodCount, 8 ) ).Where( l => real.Any( c => (c.LodMask & (1 << l)) != 0 ) ).ToList();
		if ( lods.Count == 0 )
			lods.Add( Enumerable.Range( 0, 8 ).First( l => real.Any( c => (c.LodMask & (1 << l)) != 0 ) ) );
		return lods;
	}
}

/// <summary>What the instance data says about one placed mesh (engine inches, mesh-local).</summary>
public sealed class PlacementMeshInfo
{
	public bool Ok;
	public bool Skinned;
	public Vector3 Min, Max;
	/// <summary>Largest distance of a bounds corner from the pivot.</summary>
	public float Radius;
	/// <summary>Start distance of each engine LOD (index 0 = 0): the mesh's renderLODs entry of each RED LOD it uses (MeshLoader passes the same values to WithLodDistance).</summary>
	public float[] LodStart = [];
	/// <summary>collision.cache has a mesh entry for it (the mount builds the model's collision from it by default).</summary>
	public bool Collision;
	public string? Error;

	/// <summary>Reads the mesh header (bounds, chunks, LOD distances).</summary>
	public static PlacementMeshInfo Measure( BundleIndex index, string mesh, bool oneLod, Func<string, bool>? hasCollision )
	{
		var info = new PlacementMeshInfo();
		try
		{
			if ( !index.TryGet( mesh, out var entry ) )
				throw new FileNotFoundException( "not in the bundles" );

			var parsed = W2Mesh.Parse( entry.Bundle.Read( entry ) );
			info.Skinned = parsed.IsSkinned;
			var a = PlacementExport.EngineAxes( parsed.BoundsMin );
			var b = PlacementExport.EngineAxes( parsed.BoundsMax );
			info.Min = Vector3.Min( a, b );
			info.Max = Vector3.Max( a, b );
			foreach ( var x in new[] { info.Min.X, info.Max.X } )
				foreach ( var y in new[] { info.Min.Y, info.Max.Y } )
					foreach ( var z in new[] { info.Min.Z, info.Max.Z } )
						info.Radius = MathF.Max( info.Radius, MathF.Sqrt( x * x + y * y + z * z ) );

			var real = MeshLods.RealChunks( parsed );
			if ( real.Count == 0 )
				throw new NotSupportedException( "no drawable chunks" );

			var lods = MeshLods.Levels( real, parsed.LodDistances.Count, oneLod );
			var starts = new float[lods.Count];
			for ( var level = 1; level < lods.Count; level++ )
				starts[level] = lods[level] < parsed.LodDistances.Count ? parsed.LodDistances[lods[level]] * PlacementTransform.MetresToInches : starts[level - 1];
			info.LodStart = starts;
			info.Collision = hasCollision?.Invoke( mesh ) == true;
			info.Ok = true;
		}
		catch ( Exception e )
		{
			info.Error = e.Message;
		}

		return info;
	}
}

/// <summary>
/// Which placed objects of a world are drawn instanced (by the game's Tw3PlacementInstances) instead of as prefab children: an object in a terrain tile (not outside) whose mesh has
/// at least <see cref="MinInstances"/> such objects with a plain transform (<see cref="PlacementTransform.IsPlain"/>) in the world, whose header parses and which is not skinned.
/// The mount's tile prefabs (switch <c>placeinstanced</c>) and its instance data use the same set, so an object is in exactly one of them.
/// </summary>
public sealed class PlacementInstanceSet
{
	/// <summary>Default threshold (docs\PLACEMENT.md "Instancing": measured split for White Orchard).</summary>
	public const int DefaultMinInstances = 4;

	public int MinInstances { get; private init; }

	/// <summary>Instanced meshes, in first-seen order (tile order, then placement order): the model list of the data.</summary>
	public List<string> Meshes { get; } = new();

	/// <summary>Header facts of every candidate mesh (count reached), instanced or not.</summary>
	public Dictionary<string, PlacementMeshInfo> Infos { get; } = new( StringComparer.OrdinalIgnoreCase );

	readonly HashSet<string> _set = new( StringComparer.OrdinalIgnoreCase );

	public bool IsInstancedMesh( string mesh ) => _set.Contains( mesh );

	/// <summary>True when the object goes through the instanced draw (its mesh is instanced and its own transform is plain). Only meaningful for objects of a tile.</summary>
	public bool IsInstanced( PlacedObject o ) => _set.Contains( o.Mesh ) && PlacementTransform.IsPlain( o.Matrix, out _, out _, out _ );

	/// <summary>Counts plain-transform tile objects per mesh and keeps the meshes that reach <paramref name="minInstances"/> and measure as drawable, non-skinned meshes.</summary>
	public static PlacementInstanceSet Choose( WorldPlacementWorld world, int minInstances, Func<string, PlacementMeshInfo> measure )
	{
		var set = new PlacementInstanceSet { MinInstances = Math.Max( 1, minInstances ) };
		var counts = new Dictionary<string, int>( StringComparer.OrdinalIgnoreCase );
		var order = new List<string>();
		foreach ( var key in world.Cells.Keys.OrderBy( k => k.Row ).ThenBy( k => k.Col ) )
		{
			foreach ( var o in world.Cells[key] )
			{
				if ( !PlacementTransform.IsPlain( o.Matrix, out _, out _, out _ ) )
					continue;

				if ( !counts.TryGetValue( o.Mesh, out var n ) )
					order.Add( o.Mesh );
				counts[o.Mesh] = n + 1;
			}
		}

		foreach ( var mesh in order )
		{
			if ( counts[mesh] < set.MinInstances )
				continue;

			var info = measure( mesh );
			set.Infos[mesh] = info;
			if ( !info.Ok || info.Skinned )
				continue;

			set._set.Add( mesh );
			set.Meshes.Add( mesh );
		}

		return set;
	}
}

/// <summary>Counts of one <see cref="PlacementExport.Build"/>.</summary>
public sealed class PlacementExportStats
{
	public int Instances;
	public int Cells;
	public int Models;
	public int ShadowOnlyInstances;
	public int CollisionInstances;
}

/// <summary>
/// The instanced part of a world's placement as one compact JSON document for the game's instanced renderer: <c>mount://witcher3/data/placement/&lt;world&gt;.json</c>
/// (schema in docs\PLACEMENT.md "Instancing"). Instances are grouped into 64 m cells inside each terrain tile (the culling unit), each as
/// [model, x, y, z, qx, qy, qz, qw, scale]: the transform of <see cref="PlacementTransform.ToEngine"/>, the one a prefab child gets. Engine-free: the mount and Tw3.Tool share it.
/// </summary>
public static class PlacementExport
{
	/// <summary>Culling cell edge, RED metres.</summary>
	public const float CellSize = 64f;

	public const int Stride = 9;

	/// <summary>RED metres (x, y, z) to engine inches: (y, -x, z) * 39.37, the formula of the mount's MeshLoader.Convert.</summary>
	public static Vector3 EngineAxes( Vector3 v ) => new Vector3( v.Y, -v.X, v.Z ) * PlacementTransform.MetresToInches;

	sealed class Cell
	{
		public required string Name;
		public int Row, Col;
		public Vector3 Min = new( float.MaxValue ), Max = new( float.MinValue );
		public readonly List<double> Data = new();
	}

	/// <summary>
	/// Builds the document. <paramref name="prefabsExclude"/> records whether the tile prefabs leave these objects out (the mount's <c>placeinstanced</c> switch); the game draws the
	/// instances only then, so nothing is drawn twice.
	/// </summary>
	public static string Build( WorldPlacementWorld world, PlacementInstanceSet set, bool prefabsExclude, PlacementExportStats stats )
	{
		var modelIndex = new Dictionary<string, int>( StringComparer.OrdinalIgnoreCase );
		var instanceCounts = new int[set.Meshes.Count];
		for ( var i = 0; i < set.Meshes.Count; i++ )
			modelIndex[set.Meshes[i]] = i;

		var cells = new List<Cell>();
		foreach ( var key in world.Cells.Keys.OrderBy( k => k.Row ).ThenBy( k => k.Col ) )
		{
			var byCell = new Dictionary<(int, int), Cell>();
			foreach ( var o in world.Cells[key] )
			{
				if ( !modelIndex.TryGetValue( o.Mesh, out var m ) || !PlacementTransform.IsPlain( o.Matrix, out var p, out var q, out var s ) )
					continue;

				var cx = (int)MathF.Floor( (o.Matrix[9] - world.CornerX) / CellSize );
				var cy = (int)MathF.Floor( (o.Matrix[10] - world.CornerY) / CellSize );
				if ( !byCell.TryGetValue( (cx, cy), out var cell ) )
				{
					byCell[(cx, cy)] = cell = new Cell { Name = $"tile_{key.Row}_x_{key.Col}_c{cx}_{cy}", Row = key.Row, Col = key.Col };
					cells.Add( cell );
				}

				var info = set.Infos[o.Mesh];
				cell.Data.Add( m );
				cell.Data.Add( Math.Round( p.X, 2 ) );
				cell.Data.Add( Math.Round( p.Y, 2 ) );
				cell.Data.Add( Math.Round( p.Z, 2 ) );
				cell.Data.Add( Math.Round( q.X, 6 ) );
				cell.Data.Add( Math.Round( q.Y, 6 ) );
				cell.Data.Add( Math.Round( q.Z, 6 ) );
				cell.Data.Add( Math.Round( q.W, 6 ) );
				cell.Data.Add( Math.Round( s, 5 ) );

				// World box of the instance: the transformed corners of the mesh box.
				foreach ( var x in new[] { info.Min.X, info.Max.X } )
					foreach ( var y in new[] { info.Min.Y, info.Max.Y } )
						foreach ( var z in new[] { info.Min.Z, info.Max.Z } )
						{
							var w = p + Vector3.Transform( new Vector3( x, y, z ) * s, q );
							cell.Min = Vector3.Min( cell.Min, w );
							cell.Max = Vector3.Max( cell.Max, w );
						}

				instanceCounts[m]++;
				stats.Instances++;
				if ( PlacementRules.IsShadowProxy( o.Mesh ) ) stats.ShadowOnlyInstances++;
				if ( info.Collision ) stats.CollisionInstances++;
			}
		}

		stats.Cells = cells.Count;
		stats.Models = set.Meshes.Count;
		return Write( world, set, prefabsExclude, instanceCounts, cells );
	}

	static string Write( WorldPlacementWorld world, PlacementInstanceSet set, bool prefabsExclude, int[] instanceCounts, List<Cell> cells )
	{
		using var stream = new MemoryStream();
		using ( var w = new Utf8JsonWriter( stream ) )
		{
			w.WriteStartObject();
			w.WriteNumber( "version", 1 );
			w.WriteString( "world", FoliageExport.WorldKey( world.Folder ) );
			w.WriteString( "source", world.Folder );
			w.WriteString( "units", "engine inches (RED (y, -x, z) * 39.37); instances are flat arrays of [model, x, y, z, qx, qy, qz, qw, scale] per instance (rotation as the engine's Rotation quaternion, uniform scale)" );
			w.WriteNumber( "stride", Stride );
			w.WriteNumber( "minInstances", set.MinInstances );
			w.WriteNumber( "cellSize", CellSize * PlacementTransform.MetresToInches );
			w.WriteBoolean( "prefabsExclude", prefabsExclude );

			w.WriteStartArray( "models" );
			for ( var i = 0; i < set.Meshes.Count; i++ )
			{
				var mesh = set.Meshes[i];
				var info = set.Infos[mesh];
				w.WriteStartObject();
				w.WriteString( "path", $"{mesh}.vmdl" );
				WriteVector( w, "min", info.Min );
				WriteVector( w, "max", info.Max );
				w.WriteNumber( "radius", Math.Round( info.Radius, 1 ) );
				w.WriteBoolean( "collision", info.Collision );
				w.WriteBoolean( "shadowOnly", PlacementRules.IsShadowProxy( mesh ) );
				w.WriteNumber( "instances", instanceCounts[i] );
				w.WriteStartArray( "lods" );
				foreach ( var d in info.LodStart )
					w.WriteNumberValue( Math.Round( d, 1 ) );
				w.WriteEndArray();
				w.WriteEndObject();
			}

			w.WriteEndArray();

			w.WriteStartArray( "cells" );
			foreach ( var c in cells )
			{
				w.WriteStartObject();
				w.WriteString( "name", c.Name );
				w.WriteNumber( "row", c.Row );
				w.WriteNumber( "col", c.Col );
				w.WriteNumber( "count", c.Data.Count / Stride );
				WriteVector( w, "min", c.Min );
				WriteVector( w, "max", c.Max );
				w.WriteStartArray( "i" );
				foreach ( var v in c.Data )
					w.WriteNumberValue( v );
				w.WriteEndArray();
				w.WriteEndObject();
			}

			w.WriteEndArray();
			w.WriteEndObject();
		}

		return Encoding.UTF8.GetString( stream.ToArray() );
	}

	static void WriteVector( Utf8JsonWriter w, string name, Vector3 v )
	{
		w.WriteStartArray( name );
		w.WriteNumberValue( Math.Round( v.X, 1 ) );
		w.WriteNumberValue( Math.Round( v.Y, 1 ) );
		w.WriteNumberValue( Math.Round( v.Z, 1 ) );
		w.WriteEndArray();
	}
}
