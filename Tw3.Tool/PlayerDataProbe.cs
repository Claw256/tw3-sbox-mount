using System.Globalization;
using System.Text;
using System.Xml.Linq;
using Tw3.Archive;
using Tw3.CR2W;

/// <summary>
/// Offline probes for the player's shipped gameplay data (docs\PLAYER_DATA.md): the full property tree of the player
/// entity templates, the ability XML (attribute sums, nesting), the speed table, the level table and difficulty.
/// Prints numbers and names only; nothing is written into the repo.
/// </summary>
static class PlayerDataProbe
{
	const string Bundles = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles";

	public static int Run( string[] args )
	{
		switch ( args[0] )
		{
			case "player-dump": return Dump( args[1], args.Length > 2 ? args[2] : "", args.Length > 3 ? int.Parse( args[3] ) : int.MaxValue );
			case "player-chunks": return Chunks( args[1] );
			case "player-table": return Table( args[1], args[2], args.Length > 3 ? args[3] : null );
			case "player-find": return Find( args[1], args[2] );
			case "player-xml": return Xml( args[1], args.Length > 2 ? args[2] : null );
			case "player-ability": return Ability( args.Skip( 1 ).ToArray() );
			case "player-stats": return Stats( args.Skip( 1 ).ToArray() );
			case "player-grep": return Grep( args[1], args.Length > 2 ? args[2] : ".xml" );
			case "player-speed": return Speed();
			case "player-levels": return Levels();
			case "player-difficulty": return Difficulty();
			default: Console.Error.WriteLine( $"unknown player command {args[0]}" ); return 2;
		}
	}

	// ---------------------------------------------------------------- CR2W tree

	static string Scalar( Cr2wScalar s ) => s.Text ?? (s.Real != 0 && s.Integer == 0 ? s.Real.ToString( "G9", CultureInfo.InvariantCulture ) : s.Integer.ToString( CultureInfo.InvariantCulture ));

	static void Print( StringBuilder sb, Cr2wValue v, string indent, int max )
	{
		switch ( v )
		{
			case Cr2wStruct s:
				foreach ( var f in s.Fields )
				{
					if ( f.Value is Cr2wStruct or Cr2wArray )
					{
						sb.AppendLine( $"{indent}{f.Name} : {f.TypeName}" );
						Print( sb, f.Value, indent + "  ", max );
					}
					else
						sb.AppendLine( $"{indent}{f.Name} : {f.TypeName} = {Show( f.Value )}" );
				}
				break;
			case Cr2wArray a:
				for ( var i = 0; i < a.Items.Count && i < max; i++ )
				{
					var it = a.Items[i];
					if ( it is Cr2wScalar or Cr2wRaw ) sb.AppendLine( $"{indent}[{i}] {Show( it )}" );
					else { sb.AppendLine( $"{indent}[{i}]" ); Print( sb, it, indent + "  ", max ); }
				}
				if ( a.Items.Count > max ) sb.AppendLine( $"{indent}... {a.Items.Count} items" );
				break;
		}
	}

	static string Show( Cr2wValue v ) => v switch
	{
		Cr2wScalar s => Scalar( s ),
		Cr2wRaw r => $"RAW[{r.Bytes.Length}] " + string.Join( " ", r.Bytes.Take( 24 ).Select( b => $"{b:X2}" ) ),
		_ => v.ToString() ?? "",
	};

	static Cr2wFile Open( string path )
	{
		using var index = BundleIndex.Open( Bundles );
		var data = File.Exists( path ) ? File.ReadAllBytes( path ) : index.Read( path );
		return Cr2wFile.Parse( data );
	}

	// Tw3.Tool player-dump <path> [chunk type substring] [max array items] - the typed tree with arrays printed in full
	static int Dump( string path, string filter, int max )
	{
		var f = Open( path );
		Console.WriteLine( $"{path}: {f.Data.Length} bytes, {f.Chunks.Count} chunks" );
		for ( var i = 0; i < f.Imports.Count; i++ ) Console.WriteLine( $"  import {i + 1}: {f.Imports[i].ClassName} {f.Imports[i].Path}" );
		for ( var i = 0; i < f.Chunks.Count; i++ )
		{
			var c = f.Chunks[i];
			if ( filter.Length > 0 && !c.TypeName.Contains( filter, StringComparison.OrdinalIgnoreCase ) ) continue;
			Console.WriteLine( $"[{i}] {c.TypeName} parent={c.ParentId}" );
			try
			{
				var sb = new StringBuilder();
				Print( sb, Cr2wReader.ReadChunk( f, c, out _ ), "    ", max );
				Console.Write( sb.ToString() );
			}
			catch ( Exception ex ) { Console.WriteLine( $"    ERR {ex.Message}" ); }
		}
		return 0;
	}

	static void Flatten( Cr2wValue v, string prefix, List<string> into, int arrayMax )
	{
		switch ( v )
		{
			case Cr2wStruct s:
				foreach ( var f in s.Fields )
				{
					if ( f.Value is Cr2wStruct or Cr2wArray ) Flatten( f.Value, prefix + f.Name + ".", into, arrayMax );
					else into.Add( $"{prefix}{f.Name}={Show( f.Value )}" );
				}
				break;
			case Cr2wArray a:
				for ( var i = 0; i < a.Items.Count && i < arrayMax; i++ )
				{
					if ( a.Items[i] is Cr2wScalar or Cr2wRaw ) into.Add( $"{prefix.TrimEnd( '.' )}[{i}]={Show( a.Items[i] )}" );
					else Flatten( a.Items[i], $"{prefix.TrimEnd( '.' )}[{i}].", into, arrayMax );
				}
				if ( a.Items.Count > arrayMax ) into.Add( $"{prefix.TrimEnd( '.' )}.count={a.Items.Count}" );
				break;
		}
	}

	// Tw3.Tool player-table <path> <chunk type substring> [skip field substring] - one line per matching chunk with every scalar flattened
	// (guid, transform and name noise optional through the skip filter); the compact form used to read the tuning tables.
	static int Table( string path, string filter, string? skip )
	{
		var f = Open( path );
		for ( var i = 0; i < f.Chunks.Count; i++ )
		{
			var c = f.Chunks[i];
			if ( !c.TypeName.Contains( filter, StringComparison.OrdinalIgnoreCase ) ) continue;
			var fields = new List<string>();
			try { Flatten( Cr2wReader.ReadChunk( f, c, out _ ), "", fields, 8 ); }
			catch ( Exception ex ) { fields.Add( "ERR " + ex.Message ); }
			if ( skip != null ) fields.RemoveAll( x => x.Contains( skip, StringComparison.OrdinalIgnoreCase ) );
			Console.WriteLine( $"[{i}] {c.TypeName}: " + string.Join( " ", fields ) );
		}
		return 0;
	}

	// Tw3.Tool player-chunks <path> - chunk index, type, parent and the property names of each (one line per chunk)
	static int Chunks( string path )
	{
		var f = Open( path );
		for ( var i = 0; i < f.Chunks.Count; i++ )
		{
			var c = f.Chunks[i];
			string names;
			try { names = string.Join( ",", ((Cr2wStruct)Cr2wReader.ReadChunk( f, c, out _ )).Fields.Select( x => x.Name ) ); }
			catch ( Exception ex ) { names = "ERR " + ex.Message; }
			Console.WriteLine( $"[{i}] {c.TypeName} parent={c.ParentId} :: {names}" );
		}
		return 0;
	}

	// Tw3.Tool player-find <path> <text> - every property whose name or text value contains <text> (with the chunk it is in)
	static int Find( string path, string text )
	{
		var f = Open( path );
		for ( var i = 0; i < f.Chunks.Count; i++ )
		{
			try
			{
				var sb = new StringBuilder();
				Print( sb, Cr2wReader.ReadChunk( f, f.Chunks[i], out _ ), "", int.MaxValue );
				foreach ( var line in sb.ToString().Split( '\n' ) )
					if ( line.Contains( text, StringComparison.OrdinalIgnoreCase ) ) Console.WriteLine( $"[{i}] {f.Chunks[i].TypeName}: {line.TrimEnd()}" );
			}
			catch { }
		}
		return 0;
	}

	// ---------------------------------------------------------------- ability XML

	sealed record Attr( string Name, string Type, string Min, string Max );
	sealed class AbilityDef
	{
		public string Name = "";
		public string File = "";
		public List<Attr> Attrs = new();
		public List<string> Children = new();
	}

	static Dictionary<string, AbilityDef>? abilities;

	static Dictionary<string, AbilityDef> LoadAbilities()
	{
		if ( abilities != null ) return abilities;
		abilities = new( StringComparer.Ordinal );
		using var index = BundleIndex.Open( Bundles );
		foreach ( var path in index.Files.Keys.Where( p => p.StartsWith( "gameplay/abilities/", StringComparison.OrdinalIgnoreCase ) && p.EndsWith( ".xml", StringComparison.OrdinalIgnoreCase ) ).OrderBy( p => p ) )
		{
			XDocument doc;
			var text = Encoding.UTF8.GetString( index.Read( path ) ).TrimStart( (char)0xFEFF );
			try { doc = XDocument.Parse( text ); }
			catch ( System.Xml.XmlException )
			{
				// some shipped files repeat an attribute on one tag; keep the first occurrence
				try { doc = XDocument.Parse( DedupeAttributes( text ) ); }
				catch ( Exception ex ) { Console.Error.WriteLine( $"skip {path}: {ex.Message}" ); continue; }
			}
			foreach ( var a in doc.Descendants( "ability" ) )
			{
				var name = (string?)a.Attribute( "name" );
				if ( name == null ) continue;
				var def = new AbilityDef { Name = name, File = Path.GetFileName( path ) };
				foreach ( var e in a.Elements() )
				{
					if ( e.Name.LocalName == "tags" ) continue;
					if ( (string?)e.Attribute( "is_ability" ) == "true" ) { def.Children.Add( e.Name.LocalName ); continue; }
					def.Attrs.Add( new Attr( e.Name.LocalName, (string?)e.Attribute( "type" ) ?? "?", (string?)e.Attribute( "min" ) ?? "", (string?)e.Attribute( "max" ) ?? "" ) );
				}
				abilities[name] = def;
			}
		}
		return abilities;
	}

	static string DedupeAttributes( string xml )
	{
		return System.Text.RegularExpressions.Regex.Replace( xml, @"<[A-Za-z_][^<>]*>", m =>
		{
			var seen = new HashSet<string>();
			return System.Text.RegularExpressions.Regex.Replace( m.Value, @"\s([A-Za-z_][\w\-.:]*)\s*=\s*(""[^""]*""|'[^']*')", a =>
				seen.Add( a.Groups[1].Value ) ? a.Value : "" );
		} );
	}

	static string AttrText( Attr a ) => $"{a.Name} {a.Type} {a.Min}" + (a.Max.Length > 0 && a.Max != a.Min ? $"..{a.Max}" : "");

	// Tw3.Tool player-ability <name>... - attributes of each ability and its nested (is_ability) children
	static int Ability( string[] names )
	{
		var all = LoadAbilities();
		Console.WriteLine( $"{all.Count} abilities loaded from gameplay/abilities/*.xml" );
		foreach ( var n in names )
		{
			if ( !all.TryGetValue( n, out var d ) ) { Console.WriteLine( $"{n}: not found" ); continue; }
			PrintAbility( all, d, "", new HashSet<string>() );
		}
		return 0;
	}

	static void PrintAbility( Dictionary<string, AbilityDef> all, AbilityDef d, string indent, HashSet<string> seen )
	{
		Console.WriteLine( $"{indent}{d.Name} ({d.File})" );
		foreach ( var a in d.Attrs ) Console.WriteLine( $"{indent}  {AttrText( a )}" );
		if ( !seen.Add( d.Name ) ) return;
		foreach ( var c in d.Children )
		{
			Console.WriteLine( $"{indent}  -> {c}" );
			if ( all.TryGetValue( c, out var cd ) ) PrintAbility( all, cd, indent + "    ", seen );
		}
	}

	// Sum of an attribute over abilities (children included): base, add and mult kept apart. Min and max are summed separately.
	sealed class Sum
	{
		public double BaseMin, BaseMax, AddMin, AddMax, MultMin, MultMax;
		public bool HasBase, HasAdd, HasMult;
	}

	static void Collect( Dictionary<string, AbilityDef> all, string name, Dictionary<string, Sum> into, HashSet<string> seen )
	{
		if ( !all.TryGetValue( name, out var d ) || !seen.Add( name ) ) return;
		foreach ( var a in d.Attrs )
		{
			if ( !into.TryGetValue( a.Name, out var s ) ) into[a.Name] = s = new Sum();
			var mn = double.TryParse( a.Min, NumberStyles.Float, CultureInfo.InvariantCulture, out var x ) ? x : 0;
			var mx = a.Max.Length > 0 && double.TryParse( a.Max, NumberStyles.Float, CultureInfo.InvariantCulture, out var y ) ? y : mn;
			switch ( a.Type )
			{
				case "base": s.BaseMin += mn; s.BaseMax += mx; s.HasBase = true; break;
				case "add": s.AddMin += mn; s.AddMax += mx; s.HasAdd = true; break;
				case "mult": s.MultMin += mn; s.MultMax += mx; s.HasMult = true; break;
			}
		}
		foreach ( var c in d.Children ) Collect( all, c, into, seen );
	}

	static string F( double v ) => v.ToString( "0.####", CultureInfo.InvariantCulture );

	// Tw3.Tool player-stats [--level N] [--diff Easy|Medium|Hard|Hardcore] [--filter substring] [ability...]
	// Default abilities: the entity's ConGeralt, GeraltSkills plus the global all_PC_ability. Sums base/add/mult over the lists and prints
	// base*mult+add (the script's CalculateAttributeValue). The native aggregation (is the multiplicative start 0 or 1) is NOT verified here.
	static int Stats( string[] args )
	{
		var all = LoadAbilities();
		var list = new List<string>();
		var level = 1;
		var filter = "";
		string? diff = null;
		for ( var i = 0; i < args.Length; i++ )
		{
			if ( args[i] == "--level" ) level = int.Parse( args[++i] );
			else if ( args[i] == "--filter" ) filter = args[++i];
			else if ( args[i] == "--diff" ) diff = args[++i];
			else list.Add( args[i] );
		}
		// GeraltSkills nests every skill ability, so it is not part of the default list: skills are active only when learned (pass them by name).
		if ( list.Count == 0 ) { list.Add( "all_PC_ability" ); list.Add( "ConGeralt" ); }
		for ( var l = 2; l <= level; l++ ) list.Add( $"Lvl{l}" );
		if ( diff != null ) list.Add( $"difficulty_Common{diff}" );
		var sums = new Dictionary<string, Sum>();
		var seen = new HashSet<string>();
		foreach ( var n in list )
		{
			if ( !all.ContainsKey( n ) ) { Console.WriteLine( $"(missing ability {n})" ); continue; }
			Collect( all, n, sums, seen );
		}
		Console.WriteLine( "abilities: " + string.Join( ", ", list ) );
		foreach ( var (name, s) in sums.OrderBy( k => k.Key ) )
		{
			if ( filter.Length > 0 && !name.Contains( filter, StringComparison.OrdinalIgnoreCase ) ) continue;
			var calc = s.BaseMin * (s.HasMult ? s.MultMin : 1) + s.AddMin;
			Console.WriteLine( $"{name,-40} base {F( s.BaseMin )} add {F( s.AddMin )} mult {F( s.MultMin )}   base*mult+add = {F( calc )}  [base*(1+mult)+add = {F( s.BaseMin * (1 + s.MultMin) + s.AddMin )}]" );
		}
		return 0;
	}

	// ---------------------------------------------------------------- other tables

	static string ReadText( string path )
	{
		using var index = BundleIndex.Open( Bundles );
		return Encoding.UTF8.GetString( index.Read( path ) ).TrimStart( (char)0xFEFF );
	}

	// Tw3.Tool player-xml <path> [element name filter] - print the elements of an XML in the bundles as one line each (attributes inline)
	static int Xml( string path, string? element )
	{
		var doc = XDocument.Parse( ReadText( path ) );
		foreach ( var e in doc.Descendants() )
		{
			if ( element != null && e.Name.LocalName != element ) continue;
			Console.WriteLine( $"<{e.Name.LocalName} " + string.Join( " ", e.Attributes().Select( a => $"{a.Name.LocalName}={a.Value}" ) ) + ">" );
		}
		return 0;
	}

	// Tw3.Tool player-grep <text> [ext] - bundle files of one extension (default .xml) whose text contains <text>, with the first matching line
	static int Grep( string text, string ext )
	{
		using var index = BundleIndex.Open( Bundles );
		var n = 0;
		foreach ( var (path, _) in index.Files.OrderBy( p => p.Key ) )
		{
			if ( !path.EndsWith( ext, StringComparison.OrdinalIgnoreCase ) ) continue;
			string body;
			try
			{
				var raw = index.Read( path );
				body = raw.Length > 1 && raw[0] == 0xFF && raw[1] == 0xFE ? Encoding.Unicode.GetString( raw ) : Encoding.UTF8.GetString( raw );
			}
			catch { continue; }
			var at = body.IndexOf( text, StringComparison.OrdinalIgnoreCase );
			if ( at < 0 ) continue;
			var s = body.LastIndexOf( '\n', at ) + 1;
			var e = body.IndexOf( '\n', at ); if ( e < 0 ) e = body.Length;
			Console.WriteLine( $"{path}: {body.Substring( s, Math.Min( 200, e - s ) ).Trim()}" );
			n++;
		}
		Console.WriteLine( $"{n} files" );
		return 0;
	}

	// Tw3.Tool player-speed - the speed table (speed_config.xml)
	static int Speed()
	{
		var doc = XDocument.Parse( ReadText( "gameplay/abilities/speed_config.xml" ) );
		foreach ( var e in doc.Descendants( "speedConfig" ) )
			Console.WriteLine( string.Join( " ", e.Attributes().Select( a => $"{a.Name.LocalName}={a.Value}" ) ) );
		return 0;
	}

	// Tw3.Tool player-levels - XP table and per-level vitality/attack power from the Lvl abilities
	static int Levels()
	{
		var doc = XDocument.Parse( ReadText( "gameplay/abilities/geralt_levelups.xml" ) );
		foreach ( var e in doc.Descendants() )
			if ( e.Attributes().Any() ) Console.WriteLine( $"<{e.Name.LocalName} " + string.Join( " ", e.Attributes().Select( a => $"{a.Name.LocalName}={a.Value}" ) ) + ">" );
		var all = LoadAbilities();
		double vit = 3500, ap = 0;
		for ( var l = 2; l <= 50; l++ )
		{
			if ( !all.TryGetValue( $"Lvl{l}", out var d ) ) continue;
			foreach ( var a in d.Attrs )
			{
				var v = double.Parse( a.Min, CultureInfo.InvariantCulture );
				if ( a.Name == "vitality" && a.Type == "base" ) vit += v;
				if ( a.Name == "attack_power" && a.Type == "add" ) ap += v;
			}
			if ( l is 2 or 5 or 10 or 20 or 30 or 40 or 50 ) Console.WriteLine( $"level {l}: vitality base {F( vit )}, attack_power add {F( ap )}" );
		}
		return 0;
	}

	// Tw3.Tool player-difficulty - the difficulty_* abilities and the Geralt mode bookkeeping
	static int Difficulty()
	{
		var all = LoadAbilities();
		foreach ( var d in all.Values.Where( a => a.Name.StartsWith( "difficulty_", StringComparison.OrdinalIgnoreCase ) ).OrderBy( a => a.Name ) )
			PrintAbility( all, d, "", new HashSet<string>() );
		return 0;
	}
}
