using Tw3.Archive;
using Tw3.CR2W;
using Tw3.Formats;

/// <summary>
/// Offline census of the characters (NPCs, monsters, animals) placed in a world, and the JSON export the mount would serve.
/// Sources: entities placed in the layers, encounter entities (CEncounter) with their embedded spawn trees (CSpawnTree*, CCreatureEntry),
/// external .spawntree files included by them, and the spawn points / action points / waypoints the spawn tags resolve to.
/// See docs\NPCS.md. Commands: <c>npc-survey</c>, <c>npc-chunktypes</c>, <c>npc-chunks</c>, <c>npc-export</c>.
/// </summary>
static class NpcProbe
{
	const string Bundles = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles";
	const float MetresToInches = 39.3700787f;

	public static int Run( string[] args )
	{
		switch ( args[0] )
		{
			case "npc-survey": return Survey( args[1] );
			case "npc-export": return Export( args[1], args.Length > 2 ? args[2] : null );
			case "npc-chunktypes": return ChunkTypes( args[1] );
			case "npc-chunks": return Chunks( args[1], args[2], args.Length > 3 ? int.Parse( args[3] ) : 5 );
			default: Console.Error.WriteLine( $"unknown npc command {args[0]}" ); return 2;
		}
	}

	static void Bump( Dictionary<string, int> d, string key, int n = 1 ) => d[key] = d.GetValueOrDefault( key ) + n;

	/// <summary>The world file and layer folder prefix of a world folder name, e.g. "prolog_village" gives levels/prolog_village/prolog_village.w2w.</summary>
	static (string World, string Prefix) WorldPaths( string folder ) => ($"levels/{folder}/{folder}.w2w", $"levels/{folder}/");

	static void WalkRefs( Cr2wFile f, Cr2wValue v, string where, Action<string, string> onRef )
	{
		switch ( v )
		{
			case Cr2wStruct s:
				foreach ( var fld in s.Fields ) WalkRefs( f, fld.Value, where + "." + fld.Name, onRef );
				break;
			case Cr2wArray a:
				foreach ( var item in a.Items ) WalkRefs( f, item, where + "[]", onRef );
				break;
			case Cr2wScalar sc:
				if ( sc.Text is { Length: > 0 } t && t.Contains( '.' ) && Path.HasExtension( t ) ) onRef( where, t );
				else if ( sc.Integer < 0 && -sc.Integer <= f.Imports.Count ) onRef( where, f.Imports[(int)(-sc.Integer) - 1].Path );
				break;
		}
	}

	/// <summary>All property trees of a layer file's chunks (skipping the sector data) and of the embedded streaming buffers of its entities.</summary>
	static void WalkLayerRefs( Cr2wFile file, Action<string, string> onRef )
	{
		for ( var i = 0; i < file.Chunks.Count; i++ )
		{
			var c = file.Chunks[i];
			if ( c.TypeName == "CSectorData" || c.TypeName == "CLayer" ) continue;
			Cr2wStruct s;
			try { s = Cr2wReader.ReadChunk( file, c, out _ ); }
			catch ( InvalidDataException ) { continue; }
			WalkRefs( file, s, c.TypeName, onRef );
			if ( s.Get( "streamingDataBuffer" ) is Cr2wBlob { Bytes.Length: > 0 } blob && Cr2wFile.IsCr2w( blob.Bytes ) )
			{
				var emb = Cr2wFile.Parse( blob.Bytes );
				for ( var k = 0; k < emb.Chunks.Count; k++ )
				{
					try { WalkRefs( emb, Cr2wReader.ReadChunk( emb, emb.Chunks[k], out _ ), "streamed:" + emb.Chunks[k].TypeName, onRef ); }
					catch ( InvalidDataException ) { }
				}
			}
		}
	}

	/// <summary>One property value as short text: scalars as text or number (handles as "imp:path"), arrays as count and first items.</summary>
	static string Show( Cr2wFile f, Cr2wValue v )
	{
		switch ( v )
		{
			case Cr2wScalar sc:
				if ( sc.Text is not null ) return sc.Text;
				if ( sc.Integer < 0 && -sc.Integer <= f.Imports.Count ) return "imp:" + f.Imports[(int)(-sc.Integer) - 1].Path;
				return sc.Integer != 0 ? sc.Integer.ToString() : sc.Real.ToString( "G6" );
			case Cr2wArray a:
				return $"[{a.Items.Count}] " + string.Join( " | ", a.Items.Take( 3 ).Select( i => Show( f, i ) ) );
			case Cr2wStruct s:
				return "{" + string.Join( ", ", s.Fields.Take( 6 ).Select( fl => fl.Name + "=" + Show( f, fl.Value ) ) ) + "}";
			default:
				return v.GetType().Name;
		}
	}

	// Tw3.Tool npc-survey <world folder> - census of the layer entities of one world: entity classes, templates, which templates are characters (a primary skeleton), the property names of entity chunks and every file reference of the layers by chunk type and property
	static int Survey( string folder )
	{
		using var index = BundleIndex.Open( Bundles );
		var (worldPath, prefix) = WorldPaths( folder );
		var layers = NpcExport.LayersOf( index, worldPath, prefix );
		var assembler = new CharacterAssembler( index );
		var entityClasses = new Dictionary<string, int>();
		var templates = new Dictionary<string, int>( StringComparer.OrdinalIgnoreCase );
		var classOfTemplate = new Dictionary<string, string>( StringComparer.OrdinalIgnoreCase );
		var fieldNames = new Dictionary<string, int>();
		var refs = new Dictionary<string, (int Count, string Sample)>();
		int entities = 0, withTemplate = 0, failed = 0, layerEntityOnly = 0;

		foreach ( var lp in layers )
		{
			var bytes = index.Read( lp );
			W2Layer layer;
			Cr2wFile file;
			try { layer = W2Layer.Parse( bytes ); file = Cr2wFile.Parse( bytes ); }
			catch ( Exception ex ) when ( ex is InvalidDataException or ArgumentOutOfRangeException or IndexOutOfRangeException ) { failed++; continue; }

			foreach ( var e in layer.Entities )
			{
				entities++;
				Bump( entityClasses, e.TypeName );
				if ( e.Template is null ) { layerEntityOnly++; continue; }
				withTemplate++;
				Bump( templates, e.Template );
				classOfTemplate.TryAdd( e.Template, e.TypeName );
				try
				{
					var tree = Cr2wReader.ReadChunk( file, file.Chunks[e.ChunkIndex], out _ );
					foreach ( var fld in tree.Fields ) Bump( fieldNames, $"{e.TypeName}.{fld.Name}" );
				}
				catch ( InvalidDataException ) { }
			}

			WalkLayerRefs( file, ( where, path ) =>
			{
				var ext = Path.GetExtension( path ).ToLowerInvariant();
				var key = $"{where} -> {ext}";
				var prev = refs.GetValueOrDefault( key );
				refs[key] = (prev.Count + 1, prev.Sample ?? path);
			} );
		}

		Console.WriteLine( $"world {folder}: {layers.Count} layers under {prefix} (bundle .w2l under prefix: {index.Files.Keys.Count( k => k.StartsWith( prefix, StringComparison.OrdinalIgnoreCase ) && k.EndsWith( ".w2l", StringComparison.OrdinalIgnoreCase ) )}), layer parse failures {failed}" );
		Console.WriteLine( $"entities {entities}: with template {withTemplate} ({templates.Count} distinct), without template {layerEntityOnly}" );
		Console.WriteLine( "entity classes:" );
		foreach ( var (k, n) in entityClasses.OrderByDescending( x => x.Value ) ) Console.WriteLine( $"  {n,6}  {k}" );

		var characters = new Dictionary<string, CharacterAssembly?>( StringComparer.OrdinalIgnoreCase );
		foreach ( var t in templates.Keys )
			characters[t] = assembler.Assemble( t, null );
		var charRows = templates.Where( kv => characters[kv.Key]?.Primary is not null && !characters[kv.Key]!.Unreadable ).ToList();
		Console.WriteLine( $"templates: {templates.Count}; with a primary skeleton: {charRows.Count} distinct, {charRows.Sum( kv => kv.Value )} entities" );
		Console.WriteLine( "placed templates with a primary skeleton, by count (top 40):" );
		foreach ( var (k, n) in charRows.OrderByDescending( x => x.Value ).Take( 40 ) )
			Console.WriteLine( $"  {n,5}  {k}  [{classOfTemplate[k]}] primary {characters[k]!.Primary!.ComponentType} rig {characters[k]!.Primary!.RigPath}" );
		Console.WriteLine( "entity chunk property names (top 70):" );
		foreach ( var (k, n) in fieldNames.OrderByDescending( x => x.Value ).Take( 70 ) ) Console.WriteLine( $"  {n,6}  {k}" );
		Console.WriteLine( "file references of the layers (chunk.property -> extension, count, sample):" );
		foreach ( var (k, v) in refs.OrderByDescending( x => x.Value.Count ).Take( 120 ) ) Console.WriteLine( $"  {v.Count,6}  {k}   e.g. {v.Sample}" );
		return 0;
	}

	// Tw3.Tool npc-chunktypes <world folder> - chunk class histogram of the world's layers (chunks, and layers holding the class)
	static int ChunkTypes( string folder )
	{
		using var index = BundleIndex.Open( Bundles );
		var (worldPath, prefix) = WorldPaths( folder );
		var counts = new Dictionary<string, int>();
		var layersWith = new Dictionary<string, int>();
		foreach ( var lp in NpcExport.LayersOf( index, worldPath, prefix ) )
		{
			var layer = W2Layer.Parse( index.Read( lp ) );
			foreach ( var (k, n) in layer.ChunkTypes ) { Bump( counts, k, n ); Bump( layersWith, k ); }
		}

		foreach ( var (k, n) in counts.OrderByDescending( x => x.Value ) ) Console.WriteLine( $"{n,8} chunks  {layersWith[k],5} layers  {k}" );
		return 0;
	}

	// Tw3.Tool npc-chunks <world folder> <class> [max] - every chunk of one class in the world's layers: layer, chunk index, parent chain, property values
	static int Chunks( string folder, string typeName, int max )
	{
		using var index = BundleIndex.Open( Bundles );
		var (worldPath, prefix) = WorldPaths( folder );
		int shown = 0, total = 0;
		foreach ( var lp in NpcExport.LayersOf( index, worldPath, prefix ) )
		{
			var file = Cr2wFile.Parse( index.Read( lp ) );
			for ( var i = 0; i < file.Chunks.Count; i++ )
			{
				var c = file.Chunks[i];
				if ( c.TypeName != typeName ) continue;
				total++;
				if ( shown >= max ) continue;
				shown++;
				var chain = new List<string>();
				var parent = (int)c.ParentId;
				for ( var hops = 0; parent > 0 && parent <= file.Chunks.Count && hops < 4; hops++ )
				{
					chain.Add( $"{file.Chunks[parent - 1].TypeName}#{parent}" );
					parent = (int)file.Chunks[parent - 1].ParentId;
				}

				Console.WriteLine( $"{lp} chunk {i + 1} parents [{string.Join( " <- ", chain )}]" );
				try
				{
					var s = Cr2wReader.ReadChunk( file, c, out _ );
					foreach ( var fl in s.Fields ) Console.WriteLine( $"    {fl.Name} = {Show( file, fl.Value )}" );
				}
				catch ( InvalidDataException ex ) { Console.WriteLine( "    unreadable: " + ex.Message ); }
			}
		}

		Console.WriteLine( $"{total} chunks of {typeName}, {shown} shown" );
		return 0;
	}
	// Tw3.Tool npc-export <world folder> [out.json] - the characters of a world: entities placed in the layers with a character rig, and the creatures of every encounter's spawn tree at the spawn points their tags name. Writes the JSON (default %TEMP%\tw3_npc_scratch\<folder>_npcs.json) and prints counts. See docs\NPCS.md.
	// The census is NpcExport.Build (Tw3.Core); this writes its records and the terrain check.
	static int Export( string folder, string? outPath )
	{
		using var index = BundleIndex.Open( Bundles );
		var timer = System.Diagnostics.Stopwatch.StartNew();
		var (worldPath, prefix) = WorldPaths( folder );
		var records = NpcExport.Build( index, worldPath, prefix, Console.Out );

		outPath ??= Path.Combine( Path.GetTempPath(), "tw3_npc_scratch", $"{folder}_npcs.json" );
		Directory.CreateDirectory( Path.GetDirectoryName( outPath )! );
		File.WriteAllText( outPath, NpcExport.ToJson( records, true ) );

		TerrainCheck( index, worldPath, records );
		Console.WriteLine( $"wrote {records.Count} records to {outPath} ({timer.Elapsed.TotalSeconds:F1} s)" );
		return 0;
	}


	/// <summary>Height of each record's position against the stitched level-0 terrain heights (the same orientation as <c>entity-placements</c>): median and share within 1 m and 3 m, per source.</summary>
	static void TerrainCheck( BundleIndex index, string worldPath, List<NpcExport.NpcRecord> records )
	{
		var world = W2World.Parse( index.Read( worldPath ) );
		var t = world.Terrain;
		var n = (int)t.NumTilesPerEdge;
		var res = (int)t.TileRes;
		var size = n * res;
		var heights = new float[size * size];
		var scale = (t.HighestElevation - t.LowestElevation) / 65535f;
		for ( var i = 0; i < t.TilePaths.Count; i++ )
		{
			var tp = BundleIndex.NormalizePath( t.TilePaths[i] );
			var tile = W2Terrain.Parse( index.Read( tp ) );
			var level = tile.Levels[0];
			var map = W2Terrain.ReadU16Map( index.Read( tile.BufferPath( tp, level.HeightBuffer ) ), level.Resolution );
			int row = i / n, col = i % n;
			for ( var y = 0; y < res; y++ )
				for ( var x = 0; x < res; x++ )
					heights[(row * res + y) * size + col * res + x] = t.LowestElevation + map[y * res + x] * scale;
		}

		float Ground( float x, float y ) => heights[Math.Clamp( (int)((y - t.CornerY) / t.TerrainSize * size), 0, size - 1 ) * size + Math.Clamp( (int)((x - t.CornerX) / t.TerrainSize * size), 0, size - 1 )];
		var bySource = records.Where( r => r.RedX > t.CornerX && r.RedX < t.CornerX + t.TerrainSize && r.RedY > t.CornerY && r.RedY < t.CornerY + t.TerrainSize ).GroupBy( r => r.Source );
		Console.WriteLine( "  terrain check (|z - ground| under the position; control: sector type 1 rows are 61 % within 1 m):" );
		foreach ( var g in bySource.OrderBy( g => g.Key ) )
		{
			var d = g.Select( r => MathF.Abs( r.RedZ - Ground( r.RedX, r.RedY ) ) ).OrderBy( x => x ).ToList();
			Console.WriteLine( $"    {g.Key,-32} {d.Count,6} records, median |dz| {d[d.Count / 2],6:F2} m, within 1 m {d.Count( x => x < 1 ) * 100.0 / d.Count,5:F1} %, within 3 m {d.Count( x => x < 3 ) * 100.0 / d.Count,5:F1} %" );
		}
	}

}
