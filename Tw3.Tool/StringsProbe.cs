using System.Diagnostics;
using System.Text;
using Tw3.Formats;

/// <summary>Offline checks for .w3strings (localized text): header, lookup, and a sweep over every language file.</summary>
static class StringsProbe
{
	const string Content0 = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0";

	/// <summary>Dispatches the strings-* commands.</summary>
	public static int Run( string[] args )
	{
		Console.OutputEncoding = Encoding.UTF8;
		switch ( args[0] )
		{
			case "strings-sweep": return Sweep();
			case "strings-bad": return args.Length < 2 ? Usage() : Bad( args[1] );
			case "strings-info": return args.Length < 2 ? Usage() : Info( args[1] );
			case "strings-get": return args.Length < 3 ? Usage() : Get( args[1], args[2], args.Length > 3 ? args[3] : null );
			default: return Usage();
		}
	}

	static int Usage()
	{
		Console.Error.WriteLine( "strings-sweep                      decode every <lang>.w3strings of content0 and check all invariants\n" +
			"strings-info <lang|path>           header, counts, cipher word\n" +
			"strings-bad <lang>                 strings that are not clean UTF-8 or hold control characters\n" +
			"strings-get <lang|path> <id> [br]  text for a stored id (hex with 0x, or decimal); with a plain reference language, <id> is a real id" );
		return 2;
	}

	static string PathOf( string langOrPath ) => File.Exists( langOrPath ) ? langOrPath : Path.Combine( Content0, langOrPath + ".w3strings" );

	static uint ParseId( string s ) => s.StartsWith( "0x", StringComparison.OrdinalIgnoreCase ) ? Convert.ToUInt32( s[2..], 16 ) : uint.Parse( s );

	static bool HasBadControl( string text )
	{
		foreach ( var ch in text )
			if ( ch < 0x20 && ch != '\n' && ch != '\r' && ch != '\t' && ch != '\v' ) return true;
		return false;
	}

	static int Info( string lang )
	{
		var f = W3Strings.Load( PathOf( lang ) );
		Console.WriteLine( $"version {f.Version:X}, key {f.Key:X4}, strings {f.Entries.Count}, keys {f.Keys.Count}, strings start {f.StringsStart}, data header {f.DataHeader:X8}" );
		if ( f.Encrypted ) Console.WriteLine( $"cipher word W = {f.CipherWord:X4}" );
		Console.WriteLine( $"stored ids {f.Entries[0].Id:X8} .. {f.Entries[^1].Id:X8}" );
		return 0;
	}

	static int Get( string lang, string idText, string? reference )
	{
		var f = W3Strings.Load( PathOf( lang ) );
		var id = ParseId( idText );
		if ( reference is not null )
		{
			var r = f.InferIdKey( W3Strings.Load( PathOf( reference ) ) );
			Console.WriteLine( $"id key {f.IdKey:X8} ({r.Agree} of {r.Shared} shared key rows agree)" );
			Console.WriteLine( f.GetReal( id ) ?? "(no such id)" );
		}
		else Console.WriteLine( f.Get( id ) ?? "(no such id)" );
		return 0;
	}

	// Tw3.Tool strings-bad <lang> - lists strings that are not clean UTF-8 or hold control characters (first bytes in hex, and which check failed).
	static int Bad( string lang )
	{
		var f = W3Strings.Load( PathOf( lang ) );
		var strict = new UTF8Encoding( false, true );
		var n = 0;
		foreach ( var e in f.Entries )
		{
			var b = f.GetBytes( e );
			var why = "";
			try { if ( HasBadControl( strict.GetString( b ) ) ) why = "control character"; }
			catch { why = "invalid UTF-8"; }
			if ( why.Length == 0 ) continue;
			if ( n++ < 12 ) Console.WriteLine( $"{e.Id:X8} len {e.Length}: {why}: {Convert.ToHexString( b.AsSpan( 0, Math.Min( b.Length, 24 ) ) )}" );
		}
		Console.WriteLine( $"{n} bad strings" );
		return 0;
	}

	static string Clip( string s, int n )
	{
		s = s.Replace( '\n', ' ' ).Replace( '\r', ' ' );
		return s.Length <= n ? s : s[..n] + "...";
	}

	// Tw3.Tool strings-sweep - every <lang>.w3strings in content0: parse, decode ALL strings, and check
	//   (1) the string table is strictly sorted by id and ids are unique, (2) the strings tile the data block exactly (offsets contiguous in offset order),
	//   (3) the zero terminator is in place after every string, (4) every decoded string is strict UTF-8 without control characters other than \n \r \t \v
	//   (hard failure for encrypted files, a note for plain ones: ar has 57 strings with stray Latin-1 bytes),
	//   (5) the key table is sorted by hash (dangling ids are a note), (6) for encrypted files: the id key found against the plain reference (br)
	//   is 8 decimal digits and bits 8-23 equal the cipher word the decoder found from the text.
	public static int Sweep()
	{
		Console.OutputEncoding = Encoding.UTF8;
		var files = Directory.GetFiles( Content0, "*.w3strings" ).OrderBy( p => p, StringComparer.OrdinalIgnoreCase ).ToList();
		Console.WriteLine( $"{files.Count} files in {Content0}" );
		var strict = new UTF8Encoding( false, true );
		var loaded = new Dictionary<string, W3Strings>();
		var totalFail = 0;
		var totalStrings = 0L;

		foreach ( var path in files )
		{
			var lang = Path.GetFileNameWithoutExtension( path );
			var sw = Stopwatch.StartNew();
			W3Strings f;
			byte[] raw;
			try { raw = File.ReadAllBytes( path ); f = W3Strings.Parse( raw ); }
			catch ( Exception ex ) { Console.WriteLine( $"FAIL {lang}: parse: {ex.Message}" ); totalFail++; continue; }
			loaded[lang] = f;

			var fails = new List<string>();
			void Fail( string s ) { if ( fails.Count < 5 ) fails.Add( s ); totalFail++; }

			// (1) sorted and unique
			for ( var i = 1; i < f.Entries.Count; i++ )
				if ( f.Entries[i].Id <= f.Entries[i - 1].Id ) { Fail( $"ids not strictly sorted at index {i}" ); break; }

			// (2) contiguous tiling
			long expect = 0;
			var tilingOk = true;
			foreach ( var e in f.Entries.OrderBy( e => e.Offset ) )
			{
				if ( e.Offset != expect ) { tilingOk = false; break; }
				expect = (long)e.Offset + e.Length + 1;
			}
			if ( !tilingOk ) Fail( "strings do not tile the data block" );
			var tail = raw.Length - f.StringsStart - expect;

			// (3)/(4) decode everything
			var bad = 0;
			var invalid = 0;
			var noTerm = 0;
			long bytes = 0;
			var maxLen = 0u;
			foreach ( var e in f.Entries )
			{
				maxLen = Math.Max( maxLen, e.Length );
				if ( raw[f.StringsStart + e.Offset + e.Length] != 0 ) noTerm++;
				string text;
				try { text = strict.GetString( f.GetBytes( e ) ); }
				catch { invalid++; continue; }
				bytes += e.Length;
				if ( HasBadControl( text ) ) bad++;
			}
			if ( noTerm > 0 ) Fail( $"{noTerm} strings without a zero terminator" );
			if ( bad > 0 ) Fail( $"{bad} strings with control characters" );
			if ( invalid > 0 && f.Encrypted ) Fail( $"{invalid} strings that are not valid UTF-8" );
			totalStrings += f.Entries.Count;

			// (5) key table
			var keyBad = 0;
			for ( var i = 0; i < f.Keys.Count; i++ )
			{
				if ( i > 0 && f.Keys[i].Hash < f.Keys[i - 1].Hash ) { Fail( "key table not sorted by hash" ); break; }
				if ( !f.Contains( f.Keys[i].Id ) ) keyBad++;
			}
			var notes = ( invalid > 0 && !f.Encrypted ? $", note: {invalid} strings are not valid UTF-8 (raw bytes kept)" : "" ) +
				( keyBad > 0 ? $", note: {keyBad} key rows name ids that are not in the string table" : "" );

			Console.WriteLine( $"{( fails.Count == 0 ? "ok  " : "FAIL" )} {lang,-5} key {f.Key:X4} strings {f.Entries.Count,6} keys {f.Keys.Count,5} max len {maxLen,5} text bytes {bytes,9} " +
				$"untiled tail {tail}, data header {f.DataHeader:X8}, {( f.Encrypted ? $"W {f.CipherWord:X4}" : "plain" )}, {sw.ElapsedMilliseconds} ms{notes}" );
			foreach ( var s in fails ) Console.WriteLine( "       " + s );
		}

		// (6) id keys against a plain reference
		if ( loaded.TryGetValue( "br", out var reference ) )
		{
			Console.WriteLine( "\nid key (stored = real ^ key) against br, and cipher word check:" );
			foreach ( var (lang, f) in loaded.OrderBy( l => l.Key, StringComparer.OrdinalIgnoreCase ) )
			{
				var r = f.InferIdKey( reference );
				var k = f.IdKey!.Value;
				var bcd = Enumerable.Range( 0, 8 ).All( n => ( ( k >> ( n * 4 ) ) & 15 ) <= 9 );
				var wMatch = f.Encrypted ? ( ( k >> 8 ) & 0xFFFF ) == f.CipherWord : (bool?)null;
				if ( wMatch == false ) totalFail++;
				Console.WriteLine( $"  {lang,-5} id key {k:X8} agree {r.Agree}/{r.Shared} 8 decimal digits {bcd}{( wMatch is bool m ? $" W==key[8..23] {m}" : "" )}" );
			}

			// samples: the same script keys resolved through the key tables of en, pl, de (plus the real id)
			Console.WriteLine( "\nsamples (same key hash in every language; text clipped):" );
			if ( loaded.TryGetValue( "en", out var en ) && loaded.TryGetValue( "pl", out var pl ) && loaded.TryGetValue( "de", out var de ) )
			{
				var shown = 0;
				for ( var i = 2000; i < en.Keys.Count && shown < 4; i += 3000 )
				{
					var hash = en.Keys[i].Hash;
					var t = new[] { en.GetByKeyHash( hash ), pl.GetByKeyHash( hash ), de.GetByKeyHash( hash ) };
					if ( t.Any( x => x is null || x.Length < 4 ) ) continue;
					Console.WriteLine( $"  key hash {hash:X8}, real id {en.Keys[i].Id ^ en.IdKey!.Value}" );
					Console.WriteLine( $"    en: {Clip( t[0]!, 70 )}" );
					Console.WriteLine( $"    pl: {Clip( t[1]!, 70 )}" );
					Console.WriteLine( $"    de: {Clip( t[2]!, 70 )}" );
					shown++;
				}
			}
		}

		Console.WriteLine( $"\n{totalStrings:N0} strings in {files.Count} files, {totalFail} failures" );
		return totalFail == 0 ? 0 : 1;
	}
}
