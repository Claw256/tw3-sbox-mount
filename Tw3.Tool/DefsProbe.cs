using System.Text;
using Tw3.Archive;
using Tw3.Formats;

/// <summary>Offline checks for the gameplay definition tables (.xml / .csv in the bundles), see docs/GAMEDEFS.md.</summary>
static class DefsProbe
{
	const string Bundles = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles";

	/// <summary>Dispatches the defs-* commands.</summary>
	public static int Run( string[] args )
	{
		Console.OutputEncoding = Encoding.UTF8;
		var rest = args.Skip( 1 ).Where( a => a != "--ngplus" ).ToArray();
		var ng = args.Contains( "--ngplus" );
		switch ( args[0] )
		{
			case "defs-sweep": return Sweep( ng );
			case "defs-shape": return rest.Length < 1 ? Usage() : Shape( rest[0] );
			case "defs-item": return rest.Length < 1 ? Usage() : Item( rest[0], ng );
			case "defs-ability": return rest.Length < 1 ? Usage() : Ability( rest[0], ng );
			case "defs-loot": return rest.Length < 1 ? Usage() : LootCmd( rest[0], ng );
			case "defs-recipe": return rest.Length < 1 ? Usage() : Recipe( rest[0], ng );
			case "defs-csv": return rest.Length < 1 ? Usage() : CsvCmd( rest[0], rest.Length > 1 ? int.Parse( rest[1] ) : 8 );
			case "defs-find": return rest.Length < 1 ? Usage() : Find( rest[0], ng );
			case "defs-nav": return Nav( rest.Length > 0 ? rest[0] : "levels/prolog_village/" );
			default: return Usage();
		}
	}

	static int Usage()
	{
		Console.Error.WriteLine( "defs-sweep [--ngplus]       load every .xml/.csv, counts per table type, cross-reference checks\n" +
			"defs-shape <substring>      element path tree (counts, attribute names) over every .xml whose path contains the substring\n" +
			"defs-item <name>            one item definition, its resolved abilities, recipes that make it, loot that drops it\n" +
			"defs-ability <name>         one ability: attribute lines, nested abilities, resolved totals\n" +
			"defs-loot <name>            one loot table\n" +
			"defs-recipe <name>          recipes whose schematic name or product contains the text\n" +
			"defs-csv <substring> [n]    header, row count and the first n rows of every .csv whose path contains the substring\n" +
			"defs-find <text>            names containing the text across items, abilities, loot and recipes\n" +
			"defs-nav [pathPrefix]       header facts of the .navmesh/.navtile/.navgraph/.naviobstacles/.navconfig files under the prefix (default levels/prolog_village/), see docs/NAV.md\n" +
			"(--ngplus also reads the items_plus / abilities_plus trees)" );
		return 2;
	}

	static GameDefs LoadAll( BundleIndex index, bool ng ) => GameDefs.Load( index, new DefsLoadOptions { IncludeNewGamePlus = ng } );

	static int Sweep( bool ng )
	{
		using var index = BundleIndex.Open( Bundles );
		var total = index.Files.Keys.Count( p => p.EndsWith( ".xml", StringComparison.OrdinalIgnoreCase ) || p.EndsWith( ".csv", StringComparison.OrdinalIgnoreCase ) );
		var defs = LoadAll( index, ng );
		var bad = defs.Files.Where( f => !f.Ok ).ToList();
		Console.WriteLine( $"{total} xml/csv paths in the bundles, {defs.Files.Count} loaded ({( ng ? "with" : "without" )} NG+ trees), {bad.Count} failed" );
		foreach ( var f in bad ) Console.WriteLine( $"  FAIL {f.Path}: {f.Error}" );
		Console.WriteLine( $"xml {defs.Files.Count( f => f.Kind == "xml" )}, csv {defs.Files.Count( f => f.Kind == "csv" )}" );
		foreach ( var f in defs.Files.Where( f => f.DuplicateAttrs > 0 || f.Repairs > 0 ) )
			Console.WriteLine( $"  tolerant parse: {f.Path}: {f.DuplicateAttrs} repeated attribute(s), {f.Repairs} tag repair(s)" );
		var empty = defs.Files.Where( f => f.Kind == "xml" && f.Ok && f.Rows == 0 ).ToList();
		Console.WriteLine( $"xml files with zero recognised rows: {empty.Count}" );
		foreach ( var f in empty ) Console.WriteLine( $"  {f.Path}" );

		Console.WriteLine( "\n-- typed tables --" );
		Console.WriteLine( $"abilities {defs.Abilities.Count} ({defs.Duplicates.GetValueOrDefault( "ability" )} name collisions), attribute lines {defs.Abilities.Sum( a => a.Attrs.Count )}, nested refs {defs.Abilities.Sum( a => a.Nested.Count )}" );
		Console.WriteLine( $"items {defs.Items.Count} ({defs.Duplicates.GetValueOrDefault( "item" )} name collisions), categories {defs.Categories.Count()}" );
		Console.WriteLine( $"loot tables {defs.Loot.Count} ({defs.Duplicates.GetValueOrDefault( "loot" )} name collisions), entries {defs.Loot.Sum( l => l.Entries.Count )}" );
		foreach ( var g in defs.Recipes.GroupBy( r => r.Kind ) ) Console.WriteLine( $"recipes {g.Key}: {g.Count()}, ingredient lines {g.Sum( r => r.Ingredients.Count )}" );
		Console.WriteLine( $"rewards {defs.Rewards.Count}, levels {defs.Levels.Count}" );

		Console.WriteLine( "\n-- name collisions (kind name: earlier file -> later file; first 12) --" );
		foreach ( var (k, n, a, b) in defs.DuplicateNames.Take( 12 ) ) Console.WriteLine( $"  {k} '{n}': {a} -> {b}" );

		Console.WriteLine( "\n-- item categories (items) --" );
		foreach ( var g in defs.Items.GroupBy( i => i.Category ).OrderByDescending( g => g.Count() ) )
			Console.WriteLine( $"{g.Count(),6}  {g.Key}" );

		Console.WriteLine( "\n-- generic record families (family: records, files) --" );
		foreach ( var (fam, list) in defs.RecordFamilies.OrderBy( k => k.Key, StringComparer.Ordinal ) )
			Console.WriteLine( $"{list.Count,6} {list.Select( r => r.Source ).Distinct().Count(),3}  {fam}" );

		Console.WriteLine( "\n-- csv tables (rows x columns, ragged rows) --" );
		var ragged = 0;
		foreach ( var (p, t) in defs.Csv.OrderBy( k => k.Key, StringComparer.Ordinal ) )
		{
			ragged += t.RaggedRows;
			Console.WriteLine( $"{t.Rows.Count,6} x {t.Header.Length,3} {( t.RaggedRows > 0 ? "ragged " + t.RaggedRows : "" ),-10} '{t.Delimiter}'  {p}" );
		}
		Console.WriteLine( $"csv: {defs.Csv.Count} tables, {defs.Csv.Values.Sum( t => t.Rows.Count )} data rows, {ragged} ragged rows" );

		Console.WriteLine( "\n-- cross references (unresolved name count, up to 5 examples) --" );
		void Check( string label, IEnumerable<string> names, Func<string, bool> exists )
		{
			var all = 0; var miss = new SortedSet<string>( StringComparer.Ordinal ); var missN = 0;
			foreach ( var n in names ) { all++; if ( !exists( n ) ) { missN++; miss.Add( n ); } }
			Console.WriteLine( $"{label}: {all} refs, {missN} unresolved ({miss.Count} distinct){( miss.Count > 0 ? ": " + string.Join( " | ", miss.Take( 5 ) ) : "" )}" );
		}
		Check( "item base_abilities -> ability", defs.Items.SelectMany( i => i.BaseAbilities ), n => defs.Ability( n ) != null );
		Check( "ability nested -> ability", defs.Abilities.SelectMany( a => a.Nested ), n => defs.Ability( n ) != null );
		Check( "recipe cooked item -> item", defs.Recipes.Select( r => r.CookedItem ), n => defs.Item( n ) != null );
		Check( "recipe ingredient -> item", defs.Recipes.SelectMany( r => r.Ingredients.Select( i => i.Item ) ), n => defs.Item( n ) != null );
		Check( "recipe name -> item", defs.Recipes.Select( r => r.Name ), n => defs.Item( n ) != null );
		Check( "item recycling part -> item", defs.Items.SelectMany( i => i.RecyclingParts.Select( p => p.Item ) ), n => defs.Item( n ) != null );
		Check( "loot entry -> item or loot", defs.Loot.SelectMany( l => l.Entries.Select( e => e.Name ) ), n => defs.Item( n ) != null || defs.LootTable( n ) != null );
		Check( "reward item -> item", defs.Rewards.SelectMany( r => r.Items.Select( i => i.Item ) ), n => defs.Item( n ) != null );

		Console.WriteLine( "\n-- value checks --" );
		var badNum = defs.Abilities.SelectMany( a => a.Attrs ).Count( a => a.Min > a.Max );
		Console.WriteLine( $"ability lines with min > max: {badNum}" );
		Console.WriteLine( $"ability lines by kind: {string.Join( ", ", defs.Abilities.SelectMany( a => a.Attrs ).GroupBy( a => a.Kind ).Select( g => g.Key + " " + g.Count() ) )}" );
		Console.WriteLine( $"items without price: {defs.Items.Count( i => i.Price is null )}, without weight attr: {defs.Items.Count( i => i.Weight is null )}, with non-numeric price text: {defs.Items.Count( i => i.Attrs.TryGetValue( "price", out var p ) && DefsNum.Parse( p ) is null )}" );
		Console.WriteLine( $"loot entries with chance <0 : {defs.Loot.Sum( l => l.Entries.Count( e => e.Chance < 0 ) )}, with no chance: {defs.Loot.Sum( l => l.Entries.Count( e => e.Chance is null ) )}" );
		return bad.Count == 0 ? 0 : 1;
	}

	static int Shape( string filter )
	{
		using var index = BundleIndex.Open( Bundles );
		var counts = new SortedDictionary<string, int>( StringComparer.Ordinal );
		var attrs = new Dictionary<string, SortedDictionary<string, int>>();
		var files = 0;
		foreach ( var (path, _) in index.Files )
		{
			if ( !path.EndsWith( ".xml", StringComparison.OrdinalIgnoreCase ) || !path.Contains( filter, StringComparison.OrdinalIgnoreCase ) ) continue;
			var doc = DefDoc.Parse( index.Read( path ) );
			files++;
			void Walk( DefNode e, string prefix )
			{
				var p = prefix + "/" + e.Name;
				counts[p] = counts.GetValueOrDefault( p ) + 1;
				if ( !attrs.TryGetValue( p, out var a ) ) attrs[p] = a = new( StringComparer.Ordinal );
				foreach ( var at in e.Attrs ) a[at.Key] = a.GetValueOrDefault( at.Key ) + 1;
				foreach ( var c in e.Children ) Walk( c, p );
			}
			Walk( doc.Root, "" );
		}
		Console.WriteLine( $"{files} files" );
		foreach ( var (p, n) in counts )
			Console.WriteLine( $"{n,7} {p}  [{string.Join( ", ", attrs[p].Select( kv => kv.Key + ( kv.Value == n ? "" : ":" + kv.Value ) ) )}]" );
		return 0;
	}

	static string Triple( AttrTriple t ) => $"base {t.Base:G6}  add {t.Add:G6}  mult {t.Mult:G6}";

	static int Item( string name, bool ng )
	{
		using var index = BundleIndex.Open( Bundles );
		var d = LoadAll( index, ng );
		var it = d.Item( name );
		if ( it is null ) { Console.WriteLine( "no such item (try defs-find)" ); return 1; }
		Console.WriteLine( $"{it.Name}  [{it.Category}]  from {it.Source}" );
		Console.WriteLine( $"price {it.Price}  weight {it.Weight}  durability {it.InitialDurability}/{it.MaxDurability}  stackable {it.Stackable}  loc {it.LocalisationKeyName}  icon {it.IconPath}" );
		Console.WriteLine( $"tags: {string.Join( ", ", it.Tags )}" );
		Console.WriteLine( $"attributes: {string.Join( " ", it.Attrs.Where( k => k.Key is not ( "name" or "category" ) ).Select( k => k.Key + "=" + k.Value ) )}" );
		Console.WriteLine( $"base abilities: {string.Join( ", ", it.BaseAbilities )}" );
		foreach ( var (n, t) in d.ResolveItem( name ).OrderBy( k => k.Key ) ) Console.WriteLine( $"  {n,-28} {Triple( t )}" );
		Console.WriteLine( $"recycling: {string.Join( ", ", it.RecyclingParts.Select( p => $"{p.Count} x {p.Item}" ) )}" );
		foreach ( var r in d.RecipesFor( name ) ) Console.WriteLine( $"made by {r.Kind} '{r.Name}': {string.Join( ", ", r.Ingredients.Select( i => $"{i.Quantity} x {i.Item}" ) )}" );
		foreach ( var l in d.Loot.Where( l => l.Entries.Any( e => e.Name == name ) ).Take( 8 ) )
			Console.WriteLine( $"dropped by loot '{l.Name}' ({string.Join( ", ", l.Entries.Where( e => e.Name == name ).Select( e => $"{e.QuantityMin}-{e.QuantityMax} @ {e.Chance}" ) )})" );
		return 0;
	}

	static int Ability( string name, bool ng )
	{
		using var index = BundleIndex.Open( Bundles );
		var d = LoadAll( index, ng );
		var a = d.Ability( name );
		if ( a is null ) { Console.WriteLine( "no such ability (try defs-find)" ); return 1; }
		Console.WriteLine( $"{a.Name}  from {a.Source}  tags [{string.Join( ", ", a.Tags )}]" );
		foreach ( var at in a.Attrs ) Console.WriteLine( $"  {at.Name,-28} {at.Kind,-5} min {at.Min:G6} max {( at.HasMax ? at.Max.ToString( "G6" ) : "-" )}{( at.AlwaysRandom is { } r ? " always_random=" + r : "" )}" );
		if ( a.Nested.Count > 0 ) Console.WriteLine( $"nested: {string.Join( ", ", a.Nested )}" );
		if ( a.OnAdded is not null || a.OnEnded is not null ) Console.WriteLine( $"hooks: on_added={a.OnAdded} on_ended={a.OnEnded}" );
		if ( a.Nested.Count > 0 ) foreach ( var (n, t) in d.Resolve( name ).OrderBy( k => k.Key ) ) Console.WriteLine( $"  total {n,-28} {Triple( t )}" );
		return 0;
	}

	static int LootCmd( string name, bool ng )
	{
		using var index = BundleIndex.Open( Bundles );
		var d = LoadAll( index, ng );
		var l = d.LootTable( name );
		if ( l is null ) { Console.WriteLine( "no such loot table (try defs-find)" ); return 1; }
		Console.WriteLine( $"{l.Name}  from {l.Source}  level {l.LevelMin}-{l.LevelMax}  qty {l.QuantityMin}-{l.QuantityMax}  chance {l.Chance}  respawn {l.RespawnTime}" );
		foreach ( var e in l.Entries ) Console.WriteLine( $"  {e.Name,-34} level {e.LevelMin}-{e.LevelMax}  qty {e.QuantityMin}-{e.QuantityMax}  chance {e.Chance}  respawn {e.RespawnTime}" );
		return 0;
	}

	static int Recipe( string text, bool ng )
	{
		using var index = BundleIndex.Open( Bundles );
		var d = LoadAll( index, ng );
		var n = 0;
		foreach ( var r in d.Recipes.Where( r => r.Name.Contains( text, StringComparison.OrdinalIgnoreCase ) || r.CookedItem.Contains( text, StringComparison.OrdinalIgnoreCase ) ).Take( 30 ) )
		{
			n++;
			Console.WriteLine( $"{r.Kind} '{r.Name}' -> {r.Quantity} x {r.CookedItem}  type {r.Type} level {r.Level} price {r.Price}  ({r.Source})" );
			Console.WriteLine( $"    {string.Join( ", ", r.Ingredients.Select( i => $"{i.Quantity} x {i.Item}" ) )}" );
		}
		return n == 0 ? 1 : 0;
	}

	static int CsvCmd( string filter, int rows )
	{
		using var index = BundleIndex.Open( Bundles );
		foreach ( var (path, _) in index.Files.Where( f => f.Key.EndsWith( ".csv", StringComparison.OrdinalIgnoreCase ) && f.Key.Contains( filter, StringComparison.OrdinalIgnoreCase ) ).OrderBy( f => f.Key, StringComparer.Ordinal ) )
		{
			var t = CsvTable.Parse( path, index.Read( path ) );
			Console.WriteLine( $"{path}: {t.Rows.Count} rows, delimiter '{t.Delimiter}', {t.Header.Length} columns, {t.RaggedRows} ragged" );
			Console.WriteLine( "  " + string.Join( " | ", t.Header ) );
			foreach ( var r in t.Rows.Take( rows ) ) Console.WriteLine( "  " + string.Join( " | ", r ) );
		}
		return 0;
	}

	/// <summary>Header facts of the navigation files under a path prefix (see docs/NAV.md). Reads files, prints counts and histograms only.</summary>
	static int Nav( string prefix )
	{
		using var index = BundleIndex.Open( Bundles );
		var exts = new[] { ".navmesh", ".navtile", ".navgraph", ".naviobstacles", ".navconfig" };
		var sets = new Dictionary<string, SortedSet<string>>();
		foreach ( var ext in exts )
		{
			var files = index.Files.Keys.Where( p => p.StartsWith( prefix, StringComparison.OrdinalIgnoreCase ) && p.EndsWith( ext, StringComparison.OrdinalIgnoreCase ) ).OrderBy( p => p, StringComparer.Ordinal ).ToList();
			if ( files.Count == 0 ) continue;
			sets[ext] = new( files.Select( p => Path.GetFileNameWithoutExtension( p ) ), StringComparer.Ordinal );
			var sizes = new List<int>();
			var ver = new SortedDictionary<ushort, int>();
			var second = new SortedDictionary<uint, int>();
			var sizeHist = new SortedDictionary<int, int>();
			var short3 = 0;
			// navmesh checks
			int mOk = 0, mBad = 0; long mVerts = 0;
			var mField = new SortedDictionary<uint, int>();
			var mTail = new SortedDictionary<string, int>();
			float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
			foreach ( var p in files )
			{
				var d = index.Read( p );
				sizes.Add( d.Length );
				sizeHist[d.Length] = sizeHist.GetValueOrDefault( d.Length ) + 1;
				if ( d.Length < 2 ) continue;
				var v = BitConverter.ToUInt16( d, 0 );
				ver[v] = ver.GetValueOrDefault( v ) + 1;
				if ( d.Length == 3 ) short3++;
				if ( d.Length >= 6 ) { var s = BitConverter.ToUInt32( d, 2 ); second[s] = second.GetValueOrDefault( s ) + 1; }
				if ( ext == ".navmesh" && d.Length >= 0x40 )
				{
					var vc = BitConverter.ToUInt16( d, 2 );
					var f = BitConverter.ToUInt32( d, 4 );
					mField[f] = mField.GetValueOrDefault( f ) + 1;
					var end = 0x40 + vc * 12;
					var ok = end <= d.Length;
					for ( var i = 0; ok && i < vc; i++ )
					{
						var x = BitConverter.ToSingle( d, 0x40 + i * 12 ); var y = BitConverter.ToSingle( d, 0x44 + i * 12 ); var z = BitConverter.ToSingle( d, 0x48 + i * 12 );
						if ( !float.IsFinite( x ) || !float.IsFinite( y ) || !float.IsFinite( z ) || Math.Abs( x ) > 1e5 || Math.Abs( y ) > 1e5 || Math.Abs( z ) > 1e5 ) ok = false;
						else { minX = Math.Min( minX, x ); maxX = Math.Max( maxX, x ); minY = Math.Min( minY, y ); maxY = Math.Max( maxY, y ); }
					}
					if ( ok ) { mOk++; mVerts += vc; } else mBad++;
					if ( ok && end + 8 <= d.Length )
					{
						var a = BitConverter.ToUInt32( d, end ); var b = BitConverter.ToUInt32( d, end + 4 );
						var key = $"u32@afterVerts {a},{b}";
						mTail[key] = mTail.GetValueOrDefault( key ) + 1;
					}
				}
			}
			Console.WriteLine( $"{ext}: {files.Count} files, {sizes.Sum( s => (long)s )} bytes, size {sizes.Min()}..{sizes.Max()}, {sizeHist.Count} distinct sizes, {short3} of 3 bytes" );
			Console.WriteLine( $"   first u16: {string.Join( ", ", ver.Select( kv => $"{kv.Key}x{kv.Value}" ) )}" );
			if ( ext != ".navmesh" ) Console.WriteLine( $"   u32 at +2 (top 8): {string.Join( ", ", second.OrderByDescending( kv => kv.Value ).Take( 8 ).Select( kv => $"{kv.Key}x{kv.Value}" ) )}" );
			if ( ext == ".navmesh" )
			{
				Console.WriteLine( $"   vertex region (u16 count at +2, 12-byte xyz floats from 0x40) in bounds and finite: {mOk} ok, {mBad} bad; {mVerts} vertices; x {minX:F1}..{maxX:F1} y {minY:F1}..{maxY:F1}" );
				Console.WriteLine( $"   u32 at +4 (top 8): {string.Join( ", ", mField.OrderByDescending( kv => kv.Value ).Take( 8 ).Select( kv => $"{kv.Key}x{kv.Value}" ) )}" );
				Console.WriteLine( $"   words after vertices (top 6): {string.Join( "; ", mTail.OrderByDescending( kv => kv.Value ).Take( 6 ).Select( kv => $"{kv.Key}x{kv.Value}" ) )}" );
			}
		}
		// Tile grid: names terrain_<x>x<y>
		foreach ( var (ext, names) in sets )
		{
			var tiles = names.Where( n => n.StartsWith( "terrain_", StringComparison.Ordinal ) ).Select( n => n[8..].Split( 'x' ) ).Where( a => a.Length == 2 && int.TryParse( a[0], out _ ) && int.TryParse( a[1], out _ ) ).Select( a => ( X: int.Parse( a[0] ), Y: int.Parse( a[1] ) ) ).ToList();
			if ( tiles.Count > 0 ) Console.WriteLine( $"{ext}: {tiles.Count} terrain tiles, x {tiles.Min( t => t.X )}..{tiles.Max( t => t.X )}, y {tiles.Min( t => t.Y )}..{tiles.Max( t => t.Y )}" );
		}
		if ( sets.TryGetValue( ".navtile", out var nt ) )
			foreach ( var (ext, names) in sets.Where( k => k.Key is ".navgraph" or ".naviobstacles" ) )
				Console.WriteLine( $"tile names {ext} vs .navtile: same set = {names.Where( n => n.StartsWith( "terrain_", StringComparison.Ordinal ) ).ToHashSet().SetEquals( nt )}" );
		return 0;
	}

	static int Find( string text, bool ng )
	{
		using var index = BundleIndex.Open( Bundles );
		var d = LoadAll( index, ng );
		bool M( string s ) => s.Contains( text, StringComparison.OrdinalIgnoreCase );
		foreach ( var i in d.Items.Where( i => M( i.Name ) ).Take( 40 ) ) Console.WriteLine( $"item     {i.Name}  [{i.Category}]" );
		foreach ( var a in d.Abilities.Where( a => M( a.Name ) ).Take( 40 ) ) Console.WriteLine( $"ability  {a.Name}" );
		foreach ( var l in d.Loot.Where( l => M( l.Name ) ).Take( 40 ) ) Console.WriteLine( $"loot     {l.Name}  ({l.Entries.Count} entries)" );
		foreach ( var r in d.Recipes.Where( r => M( r.Name ) ).Take( 40 ) ) Console.WriteLine( $"recipe   {r.Kind} {r.Name}" );
		return 0;
	}
}
