using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Tw3.CR2W;

namespace Tw3.Formats;

/// <summary>Terrain grid dimensions of a world, in RED world metres, for placing global water tiles.</summary>
public sealed record WaterTerrainInfo( float CornerX, float CornerY, float TileSize, int TilesPerEdge );

/// <summary>Shared water normal/foam textures by game depot path (served as <c>mount://witcher3/&lt;path&gt;</c>).</summary>
public sealed record WaterTexturesInfo( string WaveSmallNormal, string WaveMedNormal, string FoamNormal );

/// <summary>One terrain tile that intersects the global water plane (<c>minWaterHeight != 0</c> and <c>tileHeightRanges[i].Min &lt; globalLevel</c>).</summary>
public sealed record WaterGlobalTile( int Row, int Col, float MinTerrainZ );

/// <summary>One local water volume (<c>CWaterComponent</c>) from a world <c>.w2l</c> layer: polygon footprint in RED world XY metres and Z bounds.</summary>
public sealed record WaterLocalShape( string Layer, float Level, float MinZ, float MaxZ, float[][] Polygon );

/// <summary>Per-world water export document (<c>data/water/&lt;world&gt;.json</c>, schema version 1).</summary>
public sealed record WaterWorldDoc(
	int Version,
	string World,
	bool Enabled,
	float GlobalLevel,
	WaterTerrainInfo Terrain,
	WaterTexturesInfo Textures,
	WaterGlobalTile[] GlobalTiles,
	WaterLocalShape[] LocalShapes );

/// <summary>
/// Builds the per-world water JSON document (<c>data/water/&lt;world&gt;.json</c>, version 1) from a <c>.w2w</c> and its <c>.w2l</c> layers:
/// global water tiles (where <c>minWaterHeight != 0</c> and the terrain dips below <c>globalLevel</c>) and local <c>CWaterComponent</c> shapes.
/// All coordinates and heights are in RED world metres (X east, Y north, Z up).
/// </summary>
public static class WaterExport
{
	public const int SchemaVersion = 1;
	public const float DefaultGlobalLevel = 0.0f;

	public const string WaveSmallNormalPath = "environment/water/global_ocean/wave_small_n.xbm";
	public const string WaveMedNormalPath = "environment/water/global_ocean/wave_med_n.xbm";
	public const string FoamNormalPath = "fx/textures/water/foam_normals.xbm";

	static readonly JsonSerializerOptions JsonOptions = new()
	{
		DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
		Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
		WriteIndented = false,
	};

	/// <summary>Builds a <see cref="WaterWorldDoc"/> for one world from its <c>.w2w</c> bytes and a depot file reader.</summary>
	public static WaterWorldDoc Build( string world, byte[] w2w, Func<string, byte[]?> read, float globalLevel = DefaultGlobalLevel )
	{
		var wd = W2World.Parse( w2w );
		var t = wd.Terrain;
		var perEdge = (int)t.NumTilesPerEdge;
		var tileCount = Math.Min( t.MinWaterHeight.Count, Math.Min( t.TileHeightRanges.Count, perEdge * perEdge ) );

		var globalTiles = new List<WaterGlobalTile>();
		for ( var i = 0; i < tileCount; i++ )
		{
			if ( t.MinWaterHeight[i] == 0 )
				continue;

			var minTerrainZ = t.TileHeightRanges[i].Min;
			if ( minTerrainZ < globalLevel )
				globalTiles.Add( new WaterGlobalTile( i / perEdge, i % perEdge, minTerrainZ ) );
		}

		var localShapes = new List<WaterLocalShape>();
		var seenLayers = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		foreach ( var (_, layerInfo) in wd.AllLayers() )
		{
			if ( string.IsNullOrEmpty( layerInfo.DepotPath ) )
				continue;

			var normPath = layerInfo.DepotPath.Replace( '\\', '/' );
			if ( !seenLayers.Add( normPath ) )
				continue;

			var bytes = read( layerInfo.DepotPath );
			if ( bytes is null || !Cr2wFile.IsCr2w( bytes ) )
				continue;

			ReadWaterComponents( normPath, bytes, localShapes );
		}

		var terrain = new WaterTerrainInfo( t.CornerX, t.CornerY, t.NumTilesPerEdge > 0 ? t.TileSize : 0f, perEdge );
		var textures = new WaterTexturesInfo( WaveSmallNormalPath, WaveMedNormalPath, FoamNormalPath );
		return new WaterWorldDoc(
			SchemaVersion,
			world,
			!wd.Environment.DisableWaterShaders,
			globalLevel,
			terrain,
			textures,
			[.. globalTiles],
			[.. localShapes] );
	}

	/// <summary>Serializes a <see cref="WaterWorldDoc"/> to compact camelCase UTF-8 JSON.</summary>
	public static string ToJson( WaterWorldDoc doc ) => JsonSerializer.Serialize( doc, JsonOptions );

	static void ReadWaterComponents( string layerPath, byte[] data, List<WaterLocalShape> into )
	{
		Cr2wFile file;
		try
		{
			file = Cr2wFile.Parse( data );
		}
		catch ( Exception e ) when ( e is InvalidDataException or IndexOutOfRangeException or ArgumentOutOfRangeException )
		{
			return;
		}

		foreach ( var chunk in file.Chunks )
		{
			if ( chunk.TypeName != "CWaterComponent" )
				continue;

			Cr2wStruct s;
			try
			{
				s = Cr2wReader.ReadChunk( file, chunk, out _ );
			}
			catch ( Exception e ) when ( e is InvalidDataException or IndexOutOfRangeException or ArgumentOutOfRangeException )
			{
				continue;
			}

			var worldPts = s.Get<Cr2wArray>( "worldPoints" )?.Items.OfType<Cr2wStruct>().ToList();
			if ( worldPts is null || worldPts.Count == 0 )
				continue;

			var level = Float( worldPts[0], "Z" );
			var polygon = new float[worldPts.Count][];
			for ( var i = 0; i < worldPts.Count; i++ )
				polygon[i] = [Float( worldPts[i], "X" ), Float( worldPts[i], "Y" )];

			var bb = s.Get<Cr2wStruct>( "boundingBox" );
			var minZ = bb?.Get<Cr2wStruct>( "Min" ) is { } bbMin ? Float( bbMin, "Z" ) : level;
			var maxZ = bb?.Get<Cr2wStruct>( "Max" ) is { } bbMax ? Float( bbMax, "Z" ) : level;

			into.Add( new WaterLocalShape( layerPath, level, minZ, maxZ, polygon ) );
		}
	}

	static float Float( Cr2wStruct s, string name ) => s.Get<Cr2wScalar>( name ) is { } x ? (float)x.Real : 0f;
}
