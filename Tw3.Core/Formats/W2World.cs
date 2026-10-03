using System.Buffers.Binary;
using Tw3.CR2W;

namespace Tw3.Formats;

/// <summary>A layer file reference inside a layer group (CLayerInfo chunk).</summary>
public sealed record W2LayerInfo( string DepotPath, string ShortName, string BuildTag, string Guid );

/// <summary>One node of the layer group tree (CLayerGroup chunk). Child groups and layers keep the order of the file.</summary>
public sealed class W2LayerGroup
{
	public string Name { get; init; } = "";
	/// <summary>Depot folder of the group (with trailing backslash), e.g. <c>levels\prolog_village\back_road\</c>.</summary>
	public string DepotPath { get; init; } = "";
	public ulong IdHash { get; init; }
	public W2LayerGroup? Parent { get; set; }
	public List<W2LayerGroup> Groups { get; } = [];
	public List<W2LayerInfo> Layers { get; } = [];

	/// <summary>Group path from the root without the root's own name, with backslashes, e.g. <c>community\redanian_camp</c>. Matches the entries of a world's *_lg.csv file (prefixed "world\").</summary>
	public string Path => Parent is null ? Name : Parent.Parent is null ? Name : Parent.Path + "\\" + Name;
}

/// <summary>The terrain description of a world (the CClipMap chunk). Tile and heightmap data are in the .w2ter tiles and the CClipMapCookedData chunk (not decoded here).</summary>
public sealed class W2WorldTerrain
{
	public uint ClipSize { get; init; }
	public uint ClipmapSize { get; init; }
	public uint NumClipmapStackLevels { get; init; }
	public uint TileRes { get; init; }
	public int ColormapStartingMip { get; init; }
	/// <summary>Edge length of the (square) terrain in metres.</summary>
	public float TerrainSize { get; init; }
	/// <summary>World X/Y/Z of the terrain's lowest corner, metres.</summary>
	public float CornerX { get; init; }
	public float CornerY { get; init; }
	public float CornerZ { get; init; }
	public uint NumTilesPerEdge { get; init; }
	public float LowestElevation { get; init; }
	public float HighestElevation { get; init; }
	public string? Material { get; init; }
	/// <summary>Tile paths in file order (index = row * NumTilesPerEdge + column, verified against the names tile_{row}_x_{column}_res{TileRes}.w2ter).</summary>
	public List<string> TilePaths { get; } = [];
	/// <summary>Per tile: minimum and maximum terrain height in metres.</summary>
	public List<(float Min, float Max)> TileHeightRanges { get; } = [];
	public List<float> MinWaterHeight { get; } = [];
	/// <summary>Terrain texture slot parameters: two 4-component vectors (val, val2) per slot, meaning not established.</summary>
	public List<float[]> TextureParams { get; } = [];
	/// <summary>Grass (vegetation brush) per terrain texture slot; null for none.</summary>
	public List<string?> GrassBrushes { get; } = [];

	public float TileSize => TerrainSize / NumTilesPerEdge;
	public float MetresPerHeightTexel => TerrainSize / ClipmapSize;
}

/// <summary>One grass occurrence mask (CGrassCellMask): a bit per cell of <see cref="CellSize"/> metres for one SpeedTree grass species.</summary>
public sealed class W2GrassMask
{
	public string SrtFileName { get; init; } = "";
	public int FirstRow { get; init; }
	public int LastRow { get; init; }
	public int FirstCol { get; init; }
	public int LastCol { get; init; }
	public float CellSize { get; init; }
	public uint[] Bits { get; init; } = [];
}

/// <summary>World-wide environment settings (SWorldEnvironmentParameters). Resource references are depot paths.</summary>
public sealed class W2WorldEnvironment
{
	public string? EnvironmentDefinition { get; init; }
	public string? ScenesEnvironmentDefinition { get; init; }
	public string? WeatherTemplate { get; init; }
	public string? CameraDirtTexture { get; init; }
	public string? SunMesh { get; init; }
	public string? MoonMesh { get; init; }
	public string? SkyboxMesh { get; init; }
	public string? SkyboxMaterial { get; init; }
	public string? SunMaterial { get; init; }
	public string? MoonMaterial { get; init; }
	public string? LocalWindDampers { get; init; }
	public float SunYawDegrees { get; init; }
	public float SunCurveShiftFactor { get; init; }
	public bool DisableWaterShaders { get; init; }
	public int NumShadowCascades { get; init; }
	public float TerrainShadowsDistance { get; init; }
}

/// <summary>
/// A world definition (.w2w, CR2W). Chunks, verified on White Orchard (prolog_village.w2w, 1,963 chunks) and the other nine .w2w:
/// 0 CGameWorld (environment parameters, handles to the other chunks), 1 CClipMap (terrain), 2 CClipMapCookedData (raw, not decoded), 3 CUmbraScene (occlusion tiles, raw),
/// 4 CPathLibWorld, a few CMaterialInstance (sun, moon, sky), CFoliageScene + CGrassOccurrenceMap (grass masks), CMergedWorldGeometry (+ shadow data), then the layer group tree:
/// CLayerGroup chunks (the root is named "World") each followed by its CLayerInfo chunks and sub groups.
/// Handles: negative n is import n (1-based), positive n is chunk n-1.
/// </summary>
public sealed class W2World
{
	public W2WorldTerrain Terrain { get; private set; } = new();
	public W2WorldEnvironment Environment { get; private set; } = new();
	public W2LayerGroup Root { get; private set; } = new();
	public List<W2GrassMask> GrassMasks { get; } = [];
	/// <summary>Generic grass mask file (CGenericGrassMask, 1 bit per cell over the terrain).</summary>
	public string? GrassMaskPath { get; private set; }
	/// <summary>CSV (CSV text, not CR2W) of layer group paths that are hidden initially.</summary>
	public string? InitiallyHiddenGroups { get; private set; }
	public List<string> SoundBanks { get; } = [];
	public List<string> PlayGoChunks { get; } = [];
	public string? CookedExplorations { get; private set; }
	public string? CookedWaypoints { get; private set; }
	public List<string> OcclusionTiles { get; } = [];
	public List<string> VegetationBrushes { get; } = [];
	public int ChunkCount { get; private set; }
	public int LayerGroupCount { get; private set; }
	public int LayerInfoCount { get; private set; }

	/// <summary>All layers of the tree, depth first.</summary>
	public IEnumerable<(W2LayerGroup Group, W2LayerInfo Layer)> AllLayers()
	{
		var stack = new Stack<W2LayerGroup>();
		stack.Push( Root );
		while ( stack.Count > 0 )
		{
			var g = stack.Pop();
			foreach ( var l in g.Layers )
				yield return (g, l);
			for ( var i = g.Groups.Count - 1; i >= 0; i-- )
				stack.Push( g.Groups[i] );
		}
	}

	public static W2World Parse( byte[] data )
	{
		var file = Cr2wFile.Parse( data );
		var w = new W2World { ChunkCount = file.Chunks.Count };
		var chunks = file.Chunks;

		string? Ref( Cr2wValue? v )
		{
			if ( v is not Cr2wScalar s || s.Integer == 0 )
				return null;
			if ( s.Integer < 0 )
				return -s.Integer <= file.Imports.Count ? file.Imports[(int)(-s.Integer - 1)].Path : null;
			return null;
		}

		int ChunkRef( Cr2wValue? v ) => v is Cr2wScalar { Integer: > 0 } s ? (int)s.Integer - 1 : -1;
		float Fl( Cr2wStruct? s, string name ) => s?.Get<Cr2wScalar>( name ) is { } x ? (float)x.Real : 0;
		uint U( Cr2wStruct? s, string name ) => s?.Get<Cr2wScalar>( name ) is { } x ? (uint)x.Integer : 0;

		var world = chunks.Select( ( c, i ) => (c, i) ).First( x => x.c.TypeName == "CGameWorld" );
		var gw = Cr2wReader.ReadChunk( file, world.c, out _ );
		w.InitiallyHiddenGroups = Ref( gw.Get( "initialyHidenLayerGroups" ) );
		w.CookedExplorations = Ref( gw.Get( "cookedExplorations" ) );
		w.CookedWaypoints = Ref( gw.Get( "cookedWaypoints" ) );
		foreach ( var n in gw.Get<Cr2wArray>( "soundBanksDependency" )?.Items.OfType<Cr2wScalar>() ?? [] ) w.SoundBanks.Add( n.Text ?? "" );
		foreach ( var n in gw.Get<Cr2wArray>( "playGoChunks" )?.Items.OfType<Cr2wScalar>() ?? [] ) w.PlayGoChunks.Add( n.Text ?? "" );

		var env = gw.Get<Cr2wStruct>( "environmentParameters" );
		var sky = env?.Get<Cr2wStruct>( "skybox" );
		string? ChunkMaterial( Cr2wValue? v )
		{
			// Sky materials are CMaterialInstance chunks of the world file (their graph and parameters are in the chunk, not decoded here).
			var ci = ChunkRef( v );
			return ci >= 0 && ci < chunks.Count ? $"chunk {ci} ({chunks[ci].TypeName})" : Ref( v );
		}

		w.Environment = new W2WorldEnvironment
		{
			EnvironmentDefinition = Ref( env?.Get( "environmentDefinition" ) ),
			ScenesEnvironmentDefinition = Ref( env?.Get( "scenesEnvironmentDefinition" ) ),
			WeatherTemplate = Ref( env?.Get( "weatherTemplate" ) ),
			CameraDirtTexture = Ref( env?.Get( "cameraDirtTexture" ) ),
			SunMesh = Ref( sky?.Get( "sunMesh" ) ),
			MoonMesh = Ref( sky?.Get( "moonMesh" ) ),
			SkyboxMesh = Ref( sky?.Get( "skyboxMesh" ) ),
			SunMaterial = ChunkMaterial( sky?.Get( "sunMaterial" ) ),
			MoonMaterial = ChunkMaterial( sky?.Get( "moonMaterial" ) ),
			SkyboxMaterial = ChunkMaterial( sky?.Get( "skyboxMaterial" ) ),
			LocalWindDampers = Ref( env?.Get( "localWindDampers" ) ),
			SunYawDegrees = Fl( env?.Get<Cr2wStruct>( "globalLightingTrajectory" ), "yawDegrees" ),
			SunCurveShiftFactor = Fl( env?.Get<Cr2wStruct>( "globalLightingTrajectory" ), "sunCurveShiftFactor" ),
			DisableWaterShaders = env?.Get<Cr2wScalar>( "disableWaterShaders" )?.Integer != 0,
			NumShadowCascades = (int)(gw.Get<Cr2wStruct>( "shadowConfig" )?.Get<Cr2wScalar>( "numCascades" )?.Integer ?? 0),
			TerrainShadowsDistance = Fl( gw.Get<Cr2wStruct>( "shadowConfig" ), "terrainShadowsDistance" ),
		};

		// Terrain: CClipMap properties, then (trailer) u32 tile count and one handle (negative = import) per tile.
		var clipIndex = ChunkRef( gw.Get( "terrainClipMap" ) );
		if ( clipIndex >= 0 )
		{
			var cm = Cr2wReader.ReadChunk( file, chunks[clipIndex], out var clipEnd );
			var corner = cm.Get<Cr2wStruct>( "terrainCorner" );
			var t = new W2WorldTerrain
			{
				ClipSize = U( cm, "clipSize" ), ClipmapSize = U( cm, "clipmapSize" ), NumClipmapStackLevels = U( cm, "numClipmapStackLevels" ), TileRes = U( cm, "tileRes" ),
				ColormapStartingMip = (int)(cm.Get<Cr2wScalar>( "colormapStartingMip" )?.Integer ?? 0),
				TerrainSize = Fl( cm, "terrainSize" ), CornerX = Fl( corner, "X" ), CornerY = Fl( corner, "Y" ), CornerZ = Fl( corner, "Z" ),
				NumTilesPerEdge = U( cm, "numTilesPerEdge" ), LowestElevation = Fl( cm, "lowestElevation" ), HighestElevation = Fl( cm, "highestElevation" ),
				Material = Ref( cm.Get( "material" ) ),
			};

			foreach ( var item in cm.Get<Cr2wArray>( "tileHeightRanges" )?.Items.OfType<Cr2wStruct>() ?? [] ) t.TileHeightRanges.Add( (Fl( item, "X" ), Fl( item, "Y" )) );
			foreach ( var item in cm.Get<Cr2wArray>( "minWaterHeight" )?.Items.OfType<Cr2wScalar>() ?? [] ) t.MinWaterHeight.Add( (float)item.Real );
			foreach ( var item in cm.Get<Cr2wArray>( "grassBrushes" )?.Items ?? [] ) t.GrassBrushes.Add( Ref( item ) );
			foreach ( var item in cm.Get<Cr2wArray>( "textureParams" )?.Items.OfType<Cr2wStruct>() ?? [] )
			{
				var a = item.Get<Cr2wStruct>( "val" );
				var b = item.Get<Cr2wStruct>( "val2" );
				t.TextureParams.Add( [Fl( a, "X" ), Fl( a, "Y" ), Fl( a, "Z" ), Fl( a, "W" ), Fl( b, "X" ), Fl( b, "Y" ), Fl( b, "Z" ), Fl( b, "W" )] );
			}

			var at = clipEnd;
			var limit = chunks[clipIndex].DataOffset + chunks[clipIndex].DataSize;
			if ( at + 4 <= limit )
			{
				var count = (int)BinaryPrimitives.ReadUInt32LittleEndian( data.AsSpan( at ) );
				at += 4;
				for ( var i = 0; i < count && at + 4 <= limit; i++, at += 4 )
				{
					var h = BinaryPrimitives.ReadInt32LittleEndian( data.AsSpan( at ) );
					t.TilePaths.Add( h < 0 && -h <= file.Imports.Count ? file.Imports[-h - 1].Path : "" );
				}
			}

			w.Terrain = t;
		}

		foreach ( var imp in file.Imports )
		{
			if ( imp.ClassName == "CUmbraTile" ) w.OcclusionTiles.Add( imp.Path );
			else if ( imp.ClassName == "CVegetationBrush" ) w.VegetationBrushes.Add( imp.Path );
		}

		// Foliage: grass masks per species and the generic grass mask file.
		var foliageIndex = ChunkRef( gw.Get( "foliageScene" ) );
		if ( foliageIndex >= 0 )
		{
			var fs = Cr2wReader.ReadChunk( file, chunks[foliageIndex], out _ );
			w.GrassMaskPath = Ref( fs.Get( "grassMask" ) );
			var mapIndex = ChunkRef( fs.Get( "grassOccurrenceMap" ) );
			if ( mapIndex >= 0 )
			{
				var gm = Cr2wReader.ReadChunk( file, chunks[mapIndex], out _ );
				foreach ( var cell in gm.Get<Cr2wArray>( "cellMasks" )?.Items.OfType<Cr2wStruct>() ?? [] )
				{
					var mem = cell.Get<Cr2wStruct>( "bitmap" )?.Get<Cr2wArray>( "mem" )?.Items.OfType<Cr2wScalar>().Select( x => (uint)x.Integer ).ToArray() ?? [];
					w.GrassMasks.Add( new W2GrassMask
					{
						SrtFileName = cell.Get<Cr2wScalar>( "srtFileName" )?.Text ?? "",
						FirstRow = (int)(cell.Get<Cr2wScalar>( "firstRow" )?.Integer ?? 0), LastRow = (int)(cell.Get<Cr2wScalar>( "lastRow" )?.Integer ?? 0),
						FirstCol = (int)(cell.Get<Cr2wScalar>( "firstCol" )?.Integer ?? 0), LastCol = (int)(cell.Get<Cr2wScalar>( "lastCol" )?.Integer ?? 0),
						CellSize = Fl( cell, "cellSize" ), Bits = mem,
					} );
				}
			}
		}

		// Layer groups. A CLayerGroup trailer is: u32 1, u32 parent group chunk id (1-based, 0 for the root), compressed int n and n u32 child group ids,
		// compressed int m and m u32 layer info ids. A CLayerInfo trailer is a u32 parent group id.
		var groups = new Dictionary<int, W2LayerGroup>();
		var infos = new Dictionary<int, W2LayerInfo>();
		for ( var i = 0; i < chunks.Count; i++ )
		{
			var c = chunks[i];
			if ( c.TypeName == "CLayerGroup" )
			{
				var s = Cr2wReader.ReadChunk( file, c, out _ );
				var idHash = s.Get<Cr2wScalar>( "idHash" );
				groups[i] = new W2LayerGroup { Name = s.Get<Cr2wScalar>( "name" )?.Text ?? "", DepotPath = s.Get<Cr2wScalar>( "depotPath" )?.Text ?? "", IdHash = idHash is null ? 0 : (ulong)idHash.Integer };
			}
			else if ( c.TypeName == "CLayerInfo" )
			{
				var s = Cr2wReader.ReadChunk( file, c, out _ );
				infos[i] = new W2LayerInfo( s.Get<Cr2wScalar>( "depotFilePath" )?.Text ?? "", s.Get<Cr2wScalar>( "shortName" )?.Text ?? "", s.Get<Cr2wScalar>( "layerBuildTag" )?.Text ?? "", s.Get<Cr2wScalar>( "guid" )?.Text ?? "" );
			}
		}

		w.LayerGroupCount = groups.Count;
		w.LayerInfoCount = infos.Count;
		foreach ( var (index, g) in groups )
		{
			var c = chunks[index];
			Cr2wReader.ReadChunk( file, c, out var end );
			var limit = c.DataOffset + c.DataSize;
			var at = end + 8; // u32 1, u32 parent
			if ( BinaryPrimitives.ReadUInt32LittleEndian( data.AsSpan( end ) ) != 1 )
				throw new InvalidDataException( $"layer group chunk {index}: unexpected trailer version" );

			var childCount = SectorData.ReadCompressed( data, ref at, limit );
			for ( var k = 0; k < childCount; k++, at += 4 )
			{
				var child = groups[(int)BinaryPrimitives.ReadUInt32LittleEndian( data.AsSpan( at ) ) - 1];
				child.Parent = g;
				g.Groups.Add( child );
			}

			var layerCount = SectorData.ReadCompressed( data, ref at, limit );
			for ( var k = 0; k < layerCount; k++, at += 4 )
				g.Layers.Add( infos[(int)BinaryPrimitives.ReadUInt32LittleEndian( data.AsSpan( at ) ) - 1] );

			if ( at != limit )
				throw new InvalidDataException( $"layer group chunk {index}: {limit - at} bytes left" );
		}

		w.Root = groups.Values.First( g => g.Parent is null );
		return w;
	}
}

/// <summary>One entry of a vegetation brush: a SpeedTree resource with size, size variation and a spacing radius scale.</summary>
public sealed record VegetationBrushEntry( string Resource, float Size, float SizeVariation, float RadiusScale );

/// <summary>A vegetation brush (.vbrush, CVegetationBrush): a list of CVegetationBrushEntry chunks (resource handle to an import, size, sizeVar, radiusScale). Verified on all 148 files.</summary>
public sealed class W2VegetationBrush
{
	public List<VegetationBrushEntry> Entries { get; } = [];

	public static W2VegetationBrush Parse( byte[] data )
	{
		var file = Cr2wFile.Parse( data );
		var brush = new W2VegetationBrush();
		foreach ( var c in file.Chunks.Where( c => c.TypeName == "CVegetationBrushEntry" ) )
		{
			var s = Cr2wReader.ReadChunk( file, c, out _ );
			var h = s.Get<Cr2wScalar>( "resource" )?.Integer ?? 0;
			brush.Entries.Add( new VegetationBrushEntry( h < 0 && -h <= file.Imports.Count ? file.Imports[(int)(-h - 1)].Path : "", (float)(s.Get<Cr2wScalar>( "size" )?.Real ?? 0),
				(float)(s.Get<Cr2wScalar>( "sizeVar" )?.Real ?? 0), (float)(s.Get<Cr2wScalar>( "radiusScale" )?.Real ?? 0) ) );
		}

		return brush;
	}
}
