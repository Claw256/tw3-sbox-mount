using System.Text;
using System.Text.Json;
using Tw3.Archive;

namespace Tw3.Formats;

// Inside the namespace so it wins over the engine's global Vector3 when this file is linked into the mount.
using Vector3 = System.Numerics.Vector3;

/// <summary>Counts of one <see cref="GrassExport.Build"/>.</summary>
public sealed class GrassExportStats
{
	public int Cells;
	public int CellFailures;
	public int Instances;
	public int ZeroScale;
	public int MissingModelInstances;
	public int TreesSkipped;
	public int Models;
	public int ModelFailures;
	public List<string> Failures { get; } = new();
}

/// <summary>
/// Per-world grass (grass section of the <c>.flyr</c> cells, docs\S4_WORLD.md) as one compact JSON document for the game's instanced renderer
/// (<c>mount://witcher3/data/grass/&lt;world&gt;.json</c>), matching the exact <see cref="FoliageExport"/> schema so <c>Tw3InstanceField</c> consumes it directly.
/// Cell <c>min</c>/<c>max</c> bounds are computed from the grass instances (the <c>.flyr</c> header <c>bbox</c> only covers trees).
/// Positions, bounds and LOD distances are engine inches; instances are flat arrays of <c>[model, x, y, z, yaw, scale]</c> per instance.
/// </summary>
public static class GrassExport
{
	public const float MetresToInches = FoliageExport.MetresToInches;

	readonly record struct GrassInstance( int Model, float X, float Y, float Z, float Yaw, float Scale );

	sealed class ModelInfo
	{
		public required string Srt;
		public bool Ok;
		public float Radius;     // inches: largest distance of a bounds corner from the pivot
		public float RadiusXY;   // inches: largest horizontal distance of a bounds corner from the pivot
		public float MinZ, MaxZ; // inches
		public int LodCount;
		public float[] LodStart = [];
		public int Instances;
	}

	sealed class Cell
	{
		public required string Name;
		public Vector3 Min = new( float.MaxValue ), Max = new( float.MinValue );
		public readonly List<GrassInstance> Instances = new();
	}

	/// <summary>Builds the JSON document of one world folder. Cells that fail to parse are skipped and counted; a grass model that fails to parse drops its instances.</summary>
	public static string Build( BundleIndex index, string worldFolder, FoliageExportOptions options, GrassExportStats stats )
	{
		var convert = options.Convert ?? FoliageExport.EngineAxes;
		var folders = FoliageExport.WorldFolders( index );
		var files = FoliageExport.Cells( index, worldFolder, folders );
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
			stats.TreesSkipped += parsed.Trees.Sum( t => t.Instances.Count );
			foreach ( var (grassPath, instances) in parsed.Grass )
			{
				var srt = BundleIndex.NormalizePath( grassPath );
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
						stats.MissingModelInstances++;
						continue;
					}

					var p = convert( new Vector3( i.X, i.Y, i.Z ) );
					var yaw = i.YawDegrees * (options.FlipYaw ? -1 : 1);
					cell.Instances.Add( new GrassInstance( m, p.X, p.Y, p.Z, yaw, i.Scale ) );

					var r = model.RadiusXY * i.Scale;
					cell.Min = Vector3.Min( cell.Min, new Vector3( p.X - r, p.Y - r, p.Z + model.MinZ * i.Scale ) );
					cell.Max = Vector3.Max( cell.Max, new Vector3( p.X + r, p.Y + r, p.Z + model.MaxZ * i.Scale ) );
					model.Instances++;
					stats.Instances++;
				}
			}

			if ( cell.Instances.Count > 0 )
				cells.Add( cell );
		}

		stats.Models = models.Count;
		return Write( FoliageExport.WorldKey( worldFolder ), worldFolder, options, models, cells );
	}

	/// <summary>Bounds and LOD distances of one grass SpeedTree model (SrtMeshBuild, the mount's model input).</summary>
	static ModelInfo Measure( BundleIndex index, string srt, FoliageExportOptions options, GrassExportStats stats )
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
				w.WriteBoolean( "collision", false );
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
				w.WriteNumber( "count", c.Instances.Count );
				WriteVector( w, "min", c.Min );
				WriteVector( w, "max", c.Max );
				w.WriteStartArray( "i" );
				foreach ( var inst in c.Instances )
				{
					w.WriteNumberValue( inst.Model );
					w.WriteNumberValue( Math.Round( inst.X, 1 ) );
					w.WriteNumberValue( Math.Round( inst.Y, 1 ) );
					w.WriteNumberValue( Math.Round( inst.Z, 1 ) );
					w.WriteNumberValue( Math.Round( inst.Yaw, 1 ) );
					w.WriteNumberValue( Math.Round( inst.Scale, 3 ) );
				}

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

	/// <summary>The index document (<c>data/grass/index.json</c>): world keys and their paths.</summary>
	public static string IndexJson( IEnumerable<(string Name, string Path, string Source)> worlds ) =>
		FoliageExport.IndexJson( worlds );

	/// <summary>Size in bytes of a document as UTF-8.</summary>
	public static long Utf8Size( string json ) => Encoding.UTF8.GetByteCount( json );
}
