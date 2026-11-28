using Tw3.Archive;
using Tw3.CR2W;
using Tw3.Formats;

/// <summary>
/// Placed light sources of a world (docs\LIGHTS.md): cooked sector lights (types 5 and 6), template light components and layer-own light components.
/// Commands: <c>light-survey &lt;world folder|all&gt;</c> (counts per class and source; <c>all</c> also sweeps every .w2l of the install) and
/// <c>light-export &lt;world folder&gt; &lt;out.json&gt;</c> (the JSON the mount serves at data/lights/&lt;world&gt;.json, indented).
/// </summary>
static class LightProbe
{
	const string Bundles = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles";

	public static int Run( string[] args )
	{
		switch ( args[0] )
		{
			case "light-survey": return Survey( args.Length > 1 ? args[1] : "prolog_village" );
			case "light-export": return Export( args[1], args[2] );
			default: Console.Error.WriteLine( $"unknown light command {args[0]}" ); return 2;
		}
	}

	static void Bump( Dictionary<string, int> d, string key, int n = 1 ) => d[key] = d.GetValueOrDefault( key ) + n;

	/// <summary>Every world: key (the .w2w's folder name, as the mount's data/env and data/npcs keys), .w2w path, layer prefix. The first .w2w of a folder name wins.</summary>
	static List<(string Name, string World, string Prefix)> Worlds( BundleIndex index )
	{
		var list = new List<(string, string, string)>();
		var seen = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		foreach ( var path in index.Files.Keys.Where( p => p.EndsWith( ".w2w", StringComparison.OrdinalIgnoreCase ) ) )
		{
			var parts = BundleIndex.NormalizePath( path ).Split( '/' );
			if ( parts.Length < 2 || !seen.Add( parts[^2] ) ) continue;
			list.Add( (parts[^2], BundleIndex.NormalizePath( path ), string.Join( '/', parts[..^1] ) + "/") );
		}

		return [.. list.OrderBy( w => w.Item1, StringComparer.Ordinal )];
	}

	// Tw3.Tool light-export <world folder> <out.json>
	static int Export( string name, string output )
	{
		using var index = BundleIndex.Open( Bundles );
		var w = Worlds( index ).FirstOrDefault( x => x.Name.Equals( name, StringComparison.OrdinalIgnoreCase ) );
		if ( w.Name is null ) { Console.Error.WriteLine( $"no world folder {name}" ); return 1; }

		var stats = new LightStats();
		var records = LightExport.Build( index, w.World, w.Prefix, stats );
		File.WriteAllText( output, LightExport.ToJson( records, true ) );
		Console.WriteLine( $"{w.Name}: {records.Count} lights from {stats.Layers} layers ({stats.LayerFailures} failures) -> {output} ({new FileInfo( output ).Length:N0} bytes; served text is not indented: {LightExport.ToJson( records, false ).Length:N0} chars)" );
		return stats.LayerFailures == 0 ? 0 : 1;
	}

	// Tw3.Tool light-survey <world folder|all>
	static int Survey( string name )
	{
		using var index = BundleIndex.Open( Bundles );
		var worlds = Worlds( index );
		var all = name.Equals( "all", StringComparison.OrdinalIgnoreCase );
		var chosen = all ? worlds : worlds.Where( x => x.Name.Equals( name, StringComparison.OrdinalIgnoreCase ) ).ToList();
		if ( chosen.Count == 0 ) { Console.Error.WriteLine( $"no world folder {name}; worlds: {string.Join( ", ", worlds.Select( x => x.Name ) )}" ); return 1; }

		var failures = 0;
		foreach ( var w in chosen )
		{
			var stats = new LightStats();
			var started = DateTime.Now;
			var records = LightExport.Build( index, w.World, w.Prefix, stats );
			failures += stats.LayerFailures;
			Console.WriteLine( $"== {w.Name} ({w.World}): {stats.Layers} layers, {stats.LayerFailures} failures, {stats.Entities} entities ({stats.TemplateEntities} with a template, {stats.MissingTemplates} missing), {(DateTime.Now - started).TotalSeconds:F1} s" );
			foreach ( var m in stats.FailureMessages ) Console.WriteLine( $"   FAIL {m}" );
			Console.WriteLine( $"   light records {records.Count}: " + string.Join( ", ", stats.BySourceClass.OrderByDescending( x => x.Value ).Select( x => $"{x.Key} {x.Value}" ) ) );
			Console.WriteLine( $"   related (not emitters): " + string.Join( ", ", stats.Related.OrderByDescending( x => x.Value ).Select( x => $"{x.Key} {x.Value}" ) ) );
			if ( records.Count == 0 ) continue;

			Console.WriteLine( $"   templates with lights {stats.TemplatesWithLights}; template light records not enabled (isEnabled false) {records.Count( r => r.Source == "template" && !r.Enabled )}, " +
				$"with a gameplay light switch {records.Count( r => r.GameplayLightOn is not null )} (light on {records.Count( r => r.GameplayLightOn == true )}), bone attached {records.Count( r => r.BoneAttached )}" );
			Console.WriteLine( $"   hidden at start (initially hidden layer group) {records.Count( r => r.HiddenAtStart )}; casting shadows {records.Count( r => r.CastShadows )}; spots with outerAngle > 180 {records.Count( r => r.OuterAngle > 180 )}" );
			var modes = new Dictionary<string, int>();
			foreach ( var r in records ) Bump( modes, $"{r.Source} {r.ShadowCastingMode}" );
			Console.WriteLine( "   shadow modes: " + string.Join( ", ", modes.OrderBy( x => x.Key ).Select( x => $"{x.Key} {x.Value}" ) ) );
			foreach ( var src in records.Select( r => r.Source ).Distinct() )
			{
				var rs = records.Where( r => r.Source == src ).ToList();
				string Q( Func<LightRecord, float> f ) { var v = rs.Select( f ).Order().ToList(); return $"{v[0]:G4} / {v[v.Count / 2]:G4} / {v[^1]:G4}"; }
				Console.WriteLine( $"   {src}: radius m min/median/max {Q( r => r.Radius )}, brightness {Q( r => r.Brightness )}, attenuation {Q( r => r.Attenuation )}, z m {Q( r => r.RedZ )}" );
			}

			Console.WriteLine( "   top templates: " + string.Join( ", ", stats.ByTemplate.OrderByDescending( x => x.Value ).Take( 8 ).Select( x => $"{x.Key[(x.Key.LastIndexOf( '/' ) + 1)..]} {x.Value}" ) ) );
			var colors = new Dictionary<string, int>();
			foreach ( var r in records ) Bump( colors, $"{r.Color[0]},{r.Color[1]},{r.Color[2]}" );
			Console.WriteLine( "   colours: " + string.Join( " | ", colors.OrderByDescending( x => x.Value ).Take( 8 ).Select( x => $"{x.Key} x{x.Value}" ) ) );
			if ( !all )
				HeightCheck( index, w.World, records );
		}

		if ( all )
			failures += RawSweep( index );

		Console.WriteLine( $"total failures {failures}" );
		return failures == 0 ? 0 : 1;
	}

	/// <summary>
	/// Signed height of each light above the stitched level-0 terrain under it (the same height grid and orientation as <c>npc-export</c>'s terrain check), per source:
	/// quartiles and the share between 0 and 6 m above the ground. A light placed with a wrong transform would show up far from the ground.
	/// </summary>
	static void HeightCheck( BundleIndex index, string worldPath, List<LightRecord> records )
	{
		var t = W2World.Parse( index.Read( worldPath ) ).Terrain;
		var n = (int)t.NumTilesPerEdge;
		var res = (int)t.TileRes;
		if ( n == 0 || res == 0 || t.TilePaths.Count != n * n ) { Console.WriteLine( "   height check: world has no terrain" ); return; }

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
		var inside = records.Where( r => r.RedX > t.CornerX && r.RedX < t.CornerX + t.TerrainSize && r.RedY > t.CornerY && r.RedY < t.CornerY + t.TerrainSize );
		Console.WriteLine( "   height above terrain (z - ground under the light, m):" );
		foreach ( var g in inside.GroupBy( r => r.Source ).OrderBy( g => g.Key ) )
		{
			var d = g.Select( r => r.RedZ - Ground( r.RedX, r.RedY ) ).Order().ToList();
			Console.WriteLine( $"     {g.Key,-8} {d.Count,6} lights: min {d[0]:F2}, quartiles {d[d.Count / 4]:F2} / {d[d.Count / 2]:F2} / {d[d.Count * 3 / 4]:F2}, max {d[^1]:F2}; 0..6 m above ground {d.Count( x => x is >= 0 and <= 6 ) * 100.0 / d.Count:F1} %, below ground {d.Count( x => x < 0 ) * 100.0 / d.Count:F1} %" );
		}
	}

	/// <summary>Every .w2l of the install: CSectorData parse with the light object sizes, light and related chunks in the layer and in entity streaming buffers (read with the typed reader).</summary>
	static int RawSweep( BundleIndex index )
	{
		int layers = 0, failures = 0;
		var counts = new Dictionary<string, int>();
		foreach ( var path in index.Files.Keys.Where( p => p.EndsWith( ".w2l", StringComparison.OrdinalIgnoreCase ) ) )
		{
			layers++;
			try
			{
				var f = Cr2wFile.Parse( index.Read( path ) );
				foreach ( var c in f.Chunks )
				{
					if ( c.TypeName == "CSectorData" )
					{
						foreach ( var o in SectorData.Parse( f, c ).Objects.Where( o => o.Type is 4 or 5 or 6 ) )
						{
							var expected = o.Type switch { 4 => 68, 5 => 116, _ => 128 };
							Bump( counts, o.Data.Length == expected ? $"sector type {o.Type} ({expected} bytes)" : $"sector type {o.Type} BAD SIZE {o.Data.Length}" );
							if ( o.Data.Length != expected ) failures++;
						}

						continue;
					}

					if ( c.TypeName.EndsWith( "LightComponent", StringComparison.Ordinal ) || c.TypeName == "CDimmerComponent" )
					{
						Cr2wReader.ReadChunk( f, c, out _ );
						Bump( counts, "layer chunk " + c.TypeName );
					}

					if ( c.TypeName is "CLayer" ) continue;
					Cr2wStruct s;
					try { s = Cr2wReader.ReadChunk( f, c, out _ ); }
					catch ( InvalidDataException ) { continue; }
					if ( s.Get<Cr2wBlob>( "streamingDataBuffer" ) is { Bytes.Length: > 0 } blob && Cr2wFile.IsCr2w( blob.Bytes ) )
					{
						var emb = Cr2wFile.Parse( blob.Bytes );
						foreach ( var ec in emb.Chunks.Where( ec => ec.TypeName.EndsWith( "LightComponent", StringComparison.Ordinal ) || ec.TypeName == "CDimmerComponent" ) )
						{
							// Only the emitter classes count as failures; a dimmer that the typed reader cannot take is tallied on its own line.
							try
							{
								Cr2wReader.ReadChunk( emb, ec, out _ );
								Bump( counts, "streamed " + ec.TypeName );
							}
							catch ( InvalidDataException ) when ( !LightExport.IsLightClass( ec.TypeName ) )
							{
								Bump( counts, $"streamed {ec.TypeName} UNREADABLE (embedded CR2W version {emb.Version}, {path})" );
							}
						}
					}
				}
			}
			catch ( Exception e ) when ( e is InvalidDataException or ArgumentOutOfRangeException or IndexOutOfRangeException )
			{
				failures++;
				Console.WriteLine( $"   FAIL {path}: {e.Message}" );
			}
		}

		Console.WriteLine( $"== raw sweep of every .w2l: {layers} layers, {failures} failures" );
		foreach ( var (k, n) in counts.OrderBy( x => x.Key ) ) Console.WriteLine( $"   {n,7} {k}" );
		return failures;
	}
}
