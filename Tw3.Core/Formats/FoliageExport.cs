using System.Text;
using System.Text.Json;
using Tw3.Archive;

namespace Tw3.Formats;

// Inside the namespace so it wins over the engine's global Vector3 when this file is linked into the mount.
using Vector3 = System.Numerics.Vector3;

/// <summary>Settings of <see cref="FoliageExport.Build"/>; the mount fills them from its debug switches.</summary>
public sealed class FoliageExportOptions
{
	/// <summary>Negate the stored yaw (the mount's <c>foliageyawflip</c> switch; the sign is assumed, as in FoliageLoader).</summary>
	public bool FlipYaw { get; init; }
	/// <summary>Leaf-card mode used to measure a tree's bounds (as the mount's SrtLoader builds it).</summary>
	public SrtCardMode Cards { get; init; } = SrtCardMode.Plane;
	/// <summary>Cap on the LOD count a model reports (the mount's <c>onelod</c> switch builds one LOD); null = the file's count.</summary>
	public int? MaxLods { get; init; }
	/// <summary>Report no collision for any tree (the mount's <c>nocollision</c> / <c>nosrtcollision</c> switches).</summary>
	public bool NoCollision { get; init; }
	/// <summary>RED metres to engine inches; the mount passes MeshLoader.Convert. Default <see cref="FoliageExport.EngineAxes"/> (the same formula).</summary>
	public Func<Vector3, Vector3>? Convert { get; init; }
}

/// <summary>Counts of one <see cref="FoliageExport.Build"/>.</summary>
public sealed class FoliageExportStats
{
	public int Cells;
	public int CellFailures;
	public int Instances;
	public int ZeroScale;
	public int MissingTreeInstances;
	public int GrassSkipped;
	public int Models;
	public int ModelFailures;
	public List<string> Failures { get; } = new();
}

/// <summary>
/// Per-world foliage (tree section of the <c>.flyr</c> cells, docs\S4_WORLD.md) as one compact JSON document for the game's instanced renderer
/// (<c>mount://witcher3/data/foliage/&lt;world&gt;.json</c>, schema in docs\SPEEDTREE.md "Instanced foliage data"). Positions, bounds and LOD distances are engine inches,
/// the instance transform is the one FoliageLoader gives a prefab child (position converted as mesh vertices, yaw about +Z in degrees, uniform scale). The grass section is not exported.
/// Engine-free: Tw3.Tool <c>foliage-export</c> and the mount share it.
/// </summary>
public static class FoliageExport
{
	public const float MetresToInches = 39.3700787f;

	/// <summary>RED metres (x, y, z) to engine inches: (y, -x, z) * 39.37, the formula of the mount's MeshLoader.Convert.</summary>
	public static Vector3 EngineAxes( Vector3 v ) => new Vector3( v.Y, -v.X, v.Z ) * MetresToInches;

	/// <summary>Folders (ending in '/') that hold a .w2w.</summary>
	public static List<string> WorldFolders( BundleIndex index ) =>
		index.Files.Keys.Where( k => k.EndsWith( ".w2w", StringComparison.OrdinalIgnoreCase ) ).Select( k => k[..(k.LastIndexOf( '/' ) + 1)] ).Distinct( StringComparer.OrdinalIgnoreCase ).ToList();

	/// <summary>The world key of a world folder: its last folder name (levels/prolog_village/ gives prolog_village), as for the env and lights data.</summary>
	public static string WorldKey( string worldFolder )
	{
		var parts = worldFolder.Split( '/', StringSplitOptions.RemoveEmptyEntries );
		return parts.Length > 0 ? parts[^1] : worldFolder;
	}

	/// <summary>The .flyr files a world folder owns (<see cref="FoliagePaths.OwnerWorld"/>), sorted by path.</summary>
	public static List<(string Path, BundleEntry Entry)> Cells( BundleIndex index, string worldFolder, List<string> worldFolders ) =>
		index.Files.Where( f => f.Key.EndsWith( ".flyr", StringComparison.OrdinalIgnoreCase ) && string.Equals( FoliagePaths.OwnerWorld( f.Key, worldFolders ), worldFolder, StringComparison.OrdinalIgnoreCase ) )
			.OrderBy( f => f.Key, StringComparer.Ordinal ).Select( f => (f.Key, f.Value) ).ToList();

	sealed class ModelInfo
	{
		public required string Srt;
		public bool Ok;
		public float Radius;     // inches: largest distance of a bounds corner from the pivot
		public float RadiusXY;   // inches: largest horizontal distance of a bounds corner from the pivot
		public float MinZ, MaxZ; // inches
		public bool Collision;
		public int LodCount;
		public float[] LodStart = [];
		public int Instances;
	}

	sealed class Cell
	{
		public required string Name;
		public Vector3 Min = new( float.MaxValue ), Max = new( float.MinValue );
		public readonly List<double> Data = new();
	}

	/// <summary>Builds the JSON document of one world folder. Cells that fail to parse are skipped and counted; a tree that fails to parse drops its instances.</summary>
	public static string Build( BundleIndex index, string worldFolder, FoliageExportOptions options, FoliageExportStats stats )
	{
		var convert = options.Convert ?? EngineAxes;
		var folders = WorldFolders( index );
		var files = Cells( index, worldFolder, folders );
		var models = new List<ModelInfo>();
		var modelIndex = new Dictionary<string, int>( StringComparer.OrdinalIgnoreCase );
		var cells = new List<Cell>();
		var taken = new HashSet<string>( StringComparer.OrdinalIgnoreCase );

		foreach ( var (path, entry) in files )
		{
			stats.Cells++;
			W2FoliageCell parsed;
			try
			{
				parsed = W2FoliageCell.Parse( entry.Bundle.Read( entry ) );
			}
			catch ( Exception e )
			{
				stats.CellFailures++;
				stats.Failures.Add( $"{path}: {e.Message}" );
				continue;
			}

			var fileName = path[(path.LastIndexOf( '/' ) + 1)..];
			var name = FoliagePaths.CellName( fileName ) ?? Path.GetFileNameWithoutExtension( fileName ).Replace( '.', 'p' );
			if ( !taken.Add( name ) )
			{
				name = $"{name}_{cells.Count}";
				taken.Add( name );
			}

			var cell = new Cell { Name = name };
			stats.GrassSkipped += parsed.Grass.Sum( g => g.Instances.Count );
			foreach ( var (treePath, instances) in parsed.Trees )
			{
				var srt = BundleIndex.NormalizePath( treePath );
				if ( !modelIndex.TryGetValue( srt, out var m ) )
				{
					m = models.Count;
					modelIndex[srt] = m;
					models.Add( Measure( index, srt, options, stats ) );
				}

				var model = models[m];
				foreach ( var i in instances )
				{
					if ( !(i.Scale > 0) )
					{
						stats.ZeroScale++;
						continue;
					}

					if ( !model.Ok )
					{
						stats.MissingTreeInstances++;
						continue;
					}

					var p = convert( new Vector3( i.X, i.Y, i.Z ) );
					var yaw = i.YawDegrees * (options.FlipYaw ? -1 : 1);
					cell.Data.Add( m );
					cell.Data.Add( Math.Round( p.X, 1 ) );
					cell.Data.Add( Math.Round( p.Y, 1 ) );
					cell.Data.Add( Math.Round( p.Z, 1 ) );
					cell.Data.Add( Math.Round( yaw, 2 ) );
					cell.Data.Add( Math.Round( i.Scale, 4 ) );

					var r = model.RadiusXY * i.Scale;
					cell.Min = Vector3.Min( cell.Min, new Vector3( p.X - r, p.Y - r, p.Z + model.MinZ * i.Scale ) );
					cell.Max = Vector3.Max( cell.Max, new Vector3( p.X + r, p.Y + r, p.Z + model.MaxZ * i.Scale ) );
					model.Instances++;
					stats.Instances++;
				}
			}

			if ( cell.Data.Count > 0 )
				cells.Add( cell );
		}

		stats.Models = models.Count;
		return Write( WorldKey( worldFolder ), worldFolder, options, models, cells );
	}

	/// <summary>Bounds, collision and LOD distances of one tree (SrtMeshBuild, the mount's model input; bounds include the leaf-card expansion).</summary>
	static ModelInfo Measure( BundleIndex index, string srt, FoliageExportOptions options, FoliageExportStats stats )
	{
		var info = new ModelInfo { Srt = srt };
		try
		{
			if ( !index.TryGet( srt, out var entry ) )
				throw new FileNotFoundException( "not in the bundles" );

			var geometry = SrtTree.Parse( entry.Bundle.Read( entry ) ).ReadGeometry();
			var built = SrtMeshBuild.Build( geometry, srt, options.Cards );
			var min = built.Min;
			var max = built.Max;
			if ( min.X > max.X )
			{
				min = geometry.BoundsMin;
				max = geometry.BoundsMax;
			}

			foreach ( var x in new[] { min.X, max.X } )
				foreach ( var y in new[] { min.Y, max.Y } )
				{
					info.RadiusXY = MathF.Max( info.RadiusXY, MathF.Sqrt( x * x + y * y ) * MetresToInches );
					foreach ( var z in new[] { min.Z, max.Z } )
						info.Radius = MathF.Max( info.Radius, MathF.Sqrt( x * x + y * y + z * z ) * MetresToInches );
				}

			info.MinZ = min.Z * MetresToInches;
			info.MaxZ = max.Z * MetresToInches;
			info.Collision = !options.NoCollision && built.Collision.Any( c => c.Radius > 0 );
			info.LodCount = Math.Max( 1, Math.Min( built.LodCount, options.MaxLods ?? int.MaxValue ) );
			info.LodStart = built.LodStart.Take( info.LodCount ).Select( d => d * MetresToInches ).ToArray();
			info.Ok = true;
		}
		catch ( Exception e )
		{
			stats.ModelFailures++;
			stats.Failures.Add( $"{srt}: {e.Message}" );
		}

		return info;
	}

	static string Write( string world, string worldFolder, FoliageExportOptions options, List<ModelInfo> models, List<Cell> cells )
	{
		using var stream = new MemoryStream();
		using ( var w = new Utf8JsonWriter( stream ) )
		{
			w.WriteStartObject();
			w.WriteNumber( "version", 1 );
			w.WriteString( "world", world );
			w.WriteString( "source", worldFolder );
			w.WriteString( "units", "engine inches (RED (y, -x, z) * 39.37); yaw degrees about the up axis (Z); instances are flat arrays of [model, x, y, z, yaw, scale] per instance" );
			w.WriteBoolean( "yawFlipped", options.FlipYaw );
			w.WriteNumber( "stride", 6 );

			w.WriteStartArray( "models" );
			foreach ( var m in models )
			{
				w.WriteStartObject();
				w.WriteString( "path", $"{m.Srt}.vmdl" );
				w.WriteBoolean( "ok", m.Ok );
				w.WriteNumber( "radius", Math.Round( m.Radius, 1 ) );
				w.WriteNumber( "radiusXY", Math.Round( m.RadiusXY, 1 ) );
				w.WriteNumber( "minZ", Math.Round( m.MinZ, 1 ) );
				w.WriteNumber( "maxZ", Math.Round( m.MaxZ, 1 ) );
				w.WriteBoolean( "collision", m.Collision );
				w.WriteNumber( "instances", m.Instances );
				w.WriteStartArray( "lods" );
				foreach ( var d in m.LodStart )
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
				w.WriteNumber( "count", c.Data.Count / 6 );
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

	/// <summary>The index document (<c>data/foliage/index.json</c>): world keys and their paths.</summary>
	public static string IndexJson( IEnumerable<(string Name, string Path, string Source)> worlds ) =>
		JsonSerializer.Serialize( new { worlds = worlds.Select( w => new { name = w.Name, path = w.Path, source = w.Source } ).ToList() } );

	/// <summary>Size in bytes of a document as UTF-8 (for the tool's report).</summary>
	public static long Utf8Size( string json ) => Encoding.UTF8.GetByteCount( json );
}
