using System.Text;

namespace Tw3.Formats;

/// <summary>Text decoding shared by the definition tables (BOM and UTF-16 aware).</summary>
public static class DefsText
{
	/// <summary>Decodes the bytes of an .xml / .csv: UTF-8 (BOM stripped), or UTF-16 when a UTF-16 BOM leads.</summary>
	public static string Decode( ReadOnlySpan<byte> data )
	{
		if ( data.Length >= 2 && data[0] == 0xFF && data[1] == 0xFE ) return Encoding.Unicode.GetString( data[2..] );
		if ( data.Length >= 2 && data[0] == 0xFE && data[1] == 0xFF ) return Encoding.BigEndianUnicode.GetString( data[2..] );
		if ( data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF ) data = data[3..];
		return Encoding.UTF8.GetString( data );
	}
}

/// <summary>Number parsing for definition text: invariant culture, tolerates surrounding blanks and a trailing comma.</summary>
public static class DefsNum
{
	public static double? Parse( string? s )
	{
		if ( s is null ) return null;
		s = s.Trim().TrimEnd( ',' ).Trim();
		if ( s.Length == 0 ) return null;
		return double.TryParse( s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d ) && double.IsFinite( d ) ? d : null;
	}

	/// <summary>Splits a comma separated list, trimming blanks and dropping empty entries.</summary>
	public static string[] List( string? s )
		=> s is null ? Array.Empty<string>() : s.Split( ',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries );
}

/// <summary>One element of a tolerant XML read: name, attributes (first value wins on duplicates), children, direct text.</summary>
public sealed class DefNode
{
	public string Name { get; }
	public List<KeyValuePair<string, string>> Attrs { get; } = new();
	public List<DefNode> Children { get; } = new();
	/// <summary>Concatenated, trimmed character data that sits directly inside this element.</summary>
	public string Text { get; internal set; } = "";

	public DefNode( string name ) => Name = name;

	/// <summary>Attribute value, or null when absent.</summary>
	public string? Attr( string name )
	{
		foreach ( var kv in Attrs )
			if ( kv.Key == name ) return kv.Value;
		return null;
	}

	public double? Num( string name ) => DefsNum.Parse( Attr( name ) );

	public int? Int( string name ) => Num( name ) is { } d ? (int)d : null;

	public IEnumerable<DefNode> Elements( string name )
	{
		foreach ( var c in Children )
			if ( c.Name == name ) yield return c;
	}

	public DefNode? First( string name )
	{
		foreach ( var c in Children )
			if ( c.Name == name ) return c;
		return null;
	}
}

/// <summary>
/// Tolerant XML reader for the game's definition files. The strict System.Xml parser rejects 5 files of the install
/// (a repeated attribute name, and a comment containing a double hyphen), so this one reads elements, attributes
/// (first value wins when a name repeats), text, comments, CDATA, processing instructions and the five entities,
/// and repairs mismatched end tags instead of throwing. <see cref="Repairs"/> counts the repairs it made.
/// </summary>
public sealed class DefDoc
{
	public DefNode Root { get; }
	/// <summary>Attributes repeated on one element (the later copy was dropped).</summary>
	public int DuplicateAttrs { get; }
	/// <summary>End tags that did not match the open element, plus elements still open at the end of the text.</summary>
	public int Repairs { get; }

	DefDoc( DefNode root, int dups, int repairs ) { Root = root; DuplicateAttrs = dups; Repairs = repairs; }

	public static DefDoc Parse( ReadOnlySpan<byte> data ) => Parse( DefsText.Decode( data ) );

	public static DefDoc Parse( string s )
	{
		var holder = new DefNode( "#doc" );
		var stack = new List<DefNode> { holder };
		var text = new StringBuilder();
		var dups = 0;
		var repairs = 0;
		var i = 0;
		void FlushText()
		{
			if ( text.Length > 0 )
			{
				var t = text.ToString().Trim();
				if ( t.Length > 0 ) stack[^1].Text = stack[^1].Text.Length == 0 ? t : stack[^1].Text + " " + t;
				text.Clear();
			}
		}
		while ( i < s.Length )
		{
			var lt = s.IndexOf( '<', i );
			if ( lt < 0 ) { text.Append( Unescape( s.AsSpan( i ) ) ); break; }
			if ( lt > i ) text.Append( Unescape( s.AsSpan( i, lt - i ) ) );
			i = lt;
			if ( string.CompareOrdinal( s, i, "<!--", 0, 4 ) == 0 )
			{
				var e = s.IndexOf( "-->", i + 4, StringComparison.Ordinal );
				i = e < 0 ? s.Length : e + 3;
			}
			else if ( string.CompareOrdinal( s, i, "<![CDATA[", 0, 9 ) == 0 )
			{
				var e = s.IndexOf( "]]>", i + 9, StringComparison.Ordinal );
				var end = e < 0 ? s.Length : e;
				text.Append( s, i + 9, end - i - 9 );
				i = e < 0 ? s.Length : e + 3;
			}
			else if ( string.CompareOrdinal( s, i, "<?", 0, 2 ) == 0 || string.CompareOrdinal( s, i, "<!", 0, 2 ) == 0 )
			{
				var e = s.IndexOf( '>', i );
				i = e < 0 ? s.Length : e + 1;
			}
			else if ( i + 1 < s.Length && s[i + 1] == '/' )
			{
				var e = s.IndexOf( '>', i );
				var name = s.Substring( i + 2, ( e < 0 ? s.Length : e ) - i - 2 ).Trim();
				i = e < 0 ? s.Length : e + 1;
				FlushText();
				var at = -1;
				for ( var k = stack.Count - 1; k >= 1; k-- )
					if ( stack[k].Name == name ) { at = k; break; }
				if ( at < 0 ) repairs++;
				else
				{
					if ( at != stack.Count - 1 ) repairs++;
					stack.RemoveRange( at, stack.Count - at );
				}
			}
			else
			{
				FlushText();
				i++;
				var ns = i;
				while ( i < s.Length && !char.IsWhiteSpace( s[i] ) && s[i] != '>' && s[i] != '/' ) i++;
				var node = new DefNode( s.Substring( ns, i - ns ) );
				var selfClose = false;
				while ( i < s.Length )
				{
					while ( i < s.Length && char.IsWhiteSpace( s[i] ) ) i++;
					if ( i >= s.Length ) break;
					if ( s[i] == '>' ) { i++; break; }
					if ( s[i] == '/' ) { selfClose = true; i++; continue; }
					var an = i;
					while ( i < s.Length && !char.IsWhiteSpace( s[i] ) && s[i] != '=' && s[i] != '>' && s[i] != '/' ) i++;
					var aname = s.Substring( an, i - an );
					while ( i < s.Length && char.IsWhiteSpace( s[i] ) ) i++;
					var val = "";
					if ( i < s.Length && s[i] == '=' )
					{
						i++;
						while ( i < s.Length && char.IsWhiteSpace( s[i] ) ) i++;
						if ( i < s.Length && ( s[i] == '"' || s[i] == '\'' ) )
						{
							var q = s[i];
							var e = s.IndexOf( q, i + 1 );
							if ( e < 0 ) e = s.Length;
							val = Unescape( s.AsSpan( i + 1, e - i - 1 ) );
							i = Math.Min( e + 1, s.Length );
						}
						else
						{
							var vs = i;
							while ( i < s.Length && !char.IsWhiteSpace( s[i] ) && s[i] != '>' ) i++;
							val = Unescape( s.AsSpan( vs, i - vs ) );
						}
					}
					if ( aname.Length == 0 ) { i++; continue; }
					if ( node.Attr( aname ) is not null ) dups++;
					else node.Attrs.Add( new( aname, val ) );
				}
				stack[^1].Children.Add( node );
				if ( !selfClose ) stack.Add( node );
			}
		}
		FlushText();
		repairs += stack.Count - 1;
		var root = holder.Children.Count > 0 ? holder.Children[0] : new DefNode( "" );
		return new DefDoc( root, dups, repairs );
	}

	static string Unescape( ReadOnlySpan<char> s )
	{
		if ( s.IndexOf( '&' ) < 0 ) return s.ToString();
		var sb = new StringBuilder( s.Length );
		for ( var i = 0; i < s.Length; i++ )
		{
			if ( s[i] == '&' )
			{
				var e = s[i..].IndexOf( ';' );
				if ( e > 1 && e <= 8 )
				{
					var ent = s.Slice( i + 1, e - 1 ).ToString();
					string? rep = ent switch { "amp" => "&", "lt" => "<", "gt" => ">", "quot" => "\"", "apos" => "'", _ => null };
					if ( rep is null && ent.Length > 1 && ent[0] == '#' )
					{
						var ok = ent[1] is 'x' or 'X'
							? int.TryParse( ent.AsSpan( 2 ), System.Globalization.NumberStyles.HexNumber, null, out var cp )
							: int.TryParse( ent.AsSpan( 1 ), out cp );
						if ( ok && cp > 0 && cp < 0x110000 && !( cp >= 0xD800 && cp < 0xE000 ) ) rep = char.ConvertFromUtf32( cp );
					}
					if ( rep is not null ) { sb.Append( rep ); i += e; continue; }
				}
			}
			sb.Append( s[i] );
		}
		return sb.ToString();
	}
}

/// <summary>A delimited text table; the first row is the header (checked on the CSVs that were opened, see docs/GAMEDEFS.md).</summary>
public sealed class CsvTable
{
	public string Path { get; }
	public char Delimiter { get; }
	public string[] Header { get; }
	public List<string[]> Rows { get; } = new();
	/// <summary>Data rows whose cell count differs from the header's.</summary>
	public int RaggedRows { get; private set; }

	CsvTable( string path, char delimiter, string[] header ) { Path = path; Delimiter = delimiter; Header = header; }

	public int Column( string name )
	{
		for ( var i = 0; i < Header.Length; i++ )
			if ( string.Equals( Header[i], name, StringComparison.OrdinalIgnoreCase ) ) return i;
		return -1;
	}

	/// <summary>Cell text, or null when the row is shorter than the column index.</summary>
	public static string? Cell( string[] row, int col ) => col >= 0 && col < row.Length ? row[col] : null;

	public static CsvTable Parse( string path, ReadOnlySpan<byte> data )
	{
		var text = DefsText.Decode( data );
		var rows = new List<string[]>();
		var cur = new List<string>();
		var cell = new StringBuilder();
		var quoted = false;
		var any = false;
		// Delimiter: whichever of ; , tab occurs most in the first line (semicolon in every file opened).
		var nl = text.IndexOfAny( new[] { '\r', '\n' } );
		var first = nl < 0 ? text : text[..nl];
		var delim = ';';
		var best = first.Count( c => c == ';' );
		foreach ( var d in new[] { ',', '\t' } )
		{
			var n = first.Count( c => c == d );
			if ( n > best ) { best = n; delim = d; }
		}
		void EndRow()
		{
			cur.Add( cell.ToString() ); cell.Clear();
			if ( any || cur.Count > 1 || cur[0].Length > 0 ) rows.Add( cur.ToArray() );
			cur.Clear(); any = false;
		}
		for ( var i = 0; i < text.Length; i++ )
		{
			var c = text[i];
			if ( quoted )
			{
				if ( c == '"' ) { if ( i + 1 < text.Length && text[i + 1] == '"' ) { cell.Append( '"' ); i++; } else quoted = false; }
				else cell.Append( c );
			}
			else if ( c == '"' && cell.Length == 0 ) { quoted = true; any = true; }
			else if ( c == delim ) { cur.Add( cell.ToString() ); cell.Clear(); any = true; }
			else if ( c == '\r' ) { }
			else if ( c == '\n' ) EndRow();
			else cell.Append( c );
		}
		if ( cell.Length > 0 || cur.Count > 0 ) EndRow();
		var header = rows.Count > 0 ? rows[0].Select( h => h.Trim() ).ToArray() : Array.Empty<string>();
		var t = new CsvTable( path, delim, header );
		for ( var r = 1; r < rows.Count; r++ )
		{
			t.Rows.Add( rows[r] );
			if ( rows[r].Length != header.Length ) t.RaggedRows++;
		}
		return t;
	}
}
