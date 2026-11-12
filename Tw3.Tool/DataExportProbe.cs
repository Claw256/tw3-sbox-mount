using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;

/// <summary>
/// Offline check of the mount's gameplay data resources (docs\GAMEDATA.md): <c>data-check &lt;witcher3.dll&gt; [outDir] [--all]</c>.
/// It loads the built mount DLL (so it tests the code that ships, with its own linked copy of Tw3.Core, hence reflection), runs every serializer against the install,
/// parses each result back as JSON, and prints sizes, counts and sample ids. With outDir the table files are written there (scratch use only: they are derived game data).
/// With --all every quest, phase, scene and journal summary is generated (a few minutes) and failures are counted.
/// </summary>
static class DataExportProbe
{
	const string Content0 = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0";

	public static int Run( string[] args )
	{
		Console.OutputEncoding = Encoding.UTF8;
		if ( args.Length < 2 )
		{
			Console.Error.WriteLine( "data-check <witcher3.dll> [outDir] [--all]   run the mount's data serializers against the install and check the json" );
			return 2;
		}

		var all = args.Contains( "--all" );
		var rest = args.Skip( 2 ).Where( a => a != "--all" ).ToArray();
		var outDir = rest.Length > 0 ? rest[0] : null;
		if ( outDir is not null ) Directory.CreateDirectory( outDir );

		var dllPath = Path.GetFullPath( args[1] );
		AppDomain.CurrentDomain.AssemblyResolve += ( _, e ) =>
		{
			var name = new AssemblyName( e.Name ).Name + ".dll";
			foreach ( var dir in new[] { Path.GetDirectoryName( dllPath )!, @"D:\Games\Steam\steamapps\common\sbox\bin\managed" } )
				if ( File.Exists( Path.Combine( dir, name ) ) ) return Assembly.LoadFrom( Path.Combine( dir, name ) );
			return null;
		};
		var asm = Assembly.LoadFrom( dllPath );
		Type T( string n ) => asm.GetType( "Sandbox.Mounting.Witcher3." + n ) ?? asm.GetType( "Tw3.Archive." + n ) ?? throw new Exception( "type not found: " + n );
		const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;

		var indexType = T( "BundleIndex" );
		var index = indexType.GetMethod( "Open" )!.Invoke( null, [Path.Combine( Content0, "bundles" )] )!;
		string ReadPath( string p ) => p;
		byte[] Read( string p ) => (byte[])indexType.GetMethod( "Read" )!.Invoke( index, [p] )!;
		var files = ( (System.Collections.IEnumerable)indexType.GetProperty( "Files" )!.GetValue( index )! ).Cast<object>()
			.Select( kv => (string)kv.GetType().GetProperty( "Key" )!.GetValue( kv )! ).OrderBy( p => p, StringComparer.Ordinal ).ToList();

		var ser = T( "DataSerializers" );
		string Call( string method, params object[] a ) => (string)ser.GetMethod( method, Any )!.Invoke( null, a )!;
		var layout = T( "GameDataLayout" );
		var shift = (int)layout.GetField( "BucketShift" )!.GetRawConstantValue()!;
		var maxBucket = (int)layout.GetField( "MaxBucket" )!.GetRawConstantValue()!;

		var source = Activator.CreateInstance( T( "GameDataSource" ), Any, null, [index, Content0], null )!;
		var failures = 0;
		var sw = Stopwatch.StartNew();
		var defs = source.GetType().GetProperty( "Defs" )!.GetValue( source )!;
		Console.WriteLine( $"GameDefs loaded in {sw.ElapsedMilliseconds} ms (first load of the tables)" );

		// ---- definition tables ----
		foreach ( var (name, method) in new[] { ("items", "Items"), ("abilities", "Abilities"), ("levels", "Levels"), ("loot", "Loot"), ("recipes", "Recipes"), ("rewards", "Rewards") } )
		{
			sw.Restart();
			var json = Call( method, defs );
			var ms = sw.ElapsedMilliseconds;
			using var doc = JsonDocument.Parse( json );
			var root = doc.RootElement;
			var count = root.ValueKind == JsonValueKind.Object ? root.EnumerateObject().Count() : root.GetArrayLength();
			var sample = root.ValueKind == JsonValueKind.Object ? string.Join( ", ", root.EnumerateObject().Skip( 3 ).Take( 3 ).Select( p => p.Name ) ) : string.Join( ", ", root.EnumerateArray().Take( 2 ).Select( e => e.GetRawText()[..Math.Min( 70, e.GetRawText().Length )] ) );
			Console.WriteLine( $"{name,-10} {json.Length / 1024.0,9:N0} KiB  {count,6} entries  {ms,5} ms  e.g. {sample}" );
			if ( outDir is not null ) File.WriteAllText( Path.Combine( outDir, name + ".json" ), json );
		}

		{
			var item = Call( "Items", defs );
			using var doc = JsonDocument.Parse( item );
			if ( doc.RootElement.TryGetProperty( "Long Steel Sword", out var sword ) )
				Console.WriteLine( "item 'Long Steel Sword': " + sword.GetRawText()[..Math.Min( 400, sword.GetRawText().Length )] );
			else { Console.WriteLine( "FAIL: 'Long Steel Sword' missing from items" ); failures++; }
		}

		// ---- strings ----
		var stringsType = T( "LanguageStrings" );
		var languages = (string[])source.GetType().GetProperty( "Languages" )!.GetValue( source )!;
		Console.WriteLine( $"languages ({languages.Length}): {string.Join( " ", languages )}; bucket shift {shift}, buckets 0..{maxBucket}" );
		long totalStringBytes = 0;
		var maxBucketBytes = 0;
		foreach ( var lang in languages )
		{
			sw.Restart();
			var table = Activator.CreateInstance( stringsType, lang, Content0 )!;
			var maxId = (uint)stringsType.GetProperty( "MaxRealId" )!.GetValue( table )!;
			var count = (int)stringsType.GetProperty( "Count" )!.GetValue( table )!;
			var load = sw.ElapsedMilliseconds;

			var seen = 0;
			var bytes = 0L;
			var biggest = 0;
			var nonEmptyBuckets = 0;
			for ( var b = 0; b <= maxBucket; b++ )
			{
				var d = (Dictionary<string, string>)stringsType.GetMethod( "Bucket" )!.Invoke( table, [b] )!;
				if ( d.Count == 0 ) continue;
				nonEmptyBuckets++;
				seen += d.Count;
				var size = d.Sum( kv => Encoding.UTF8.GetByteCount( kv.Value ) + kv.Key.Length + 6 );
				bytes += size;
				biggest = Math.Max( biggest, size );
				foreach ( var id in d.Keys ) if ( ( uint.Parse( id ) >> shift ) != b ) { failures++; Console.WriteLine( $"FAIL {lang}: id {id} in bucket {b}" ); }
			}

			var ok = seen == count && ( maxId >> shift ) <= maxBucket;
			if ( !ok ) failures++;
			totalStringBytes += bytes;
			maxBucketBytes = Math.Max( maxBucketBytes, biggest );
			Console.WriteLine( $"strings {lang,-5} {count,7} strings, max real id {maxId,9} (bucket {maxId >> shift}), {nonEmptyBuckets,4} non-empty buckets, ~{bytes / 1024.0 / 1024.0,5:N2} MiB, biggest bucket ~{biggest / 1024.0,6:N1} KiB, open {load} ms  {( ok ? "OK" : "FAIL: bucket sum != entries or id beyond MaxBucket" )}" );
		}

		Console.WriteLine( $"strings total ~{totalStringBytes / 1024.0 / 1024.0:N1} MiB of text over all languages, biggest bucket ~{maxBucketBytes / 1024.0:N1} KiB" );
		{
			var table = Activator.CreateInstance( stringsType, "en", Content0 )!;
			var d = (Dictionary<string, string>)stringsType.GetMethod( "Bucket" )!.Invoke( table, [1198919 >> shift] )!;
			Console.WriteLine( d.TryGetValue( "1198919", out var line ) ? $"en 1198919 (documented sample): \"{line}\"" : "FAIL: en 1198919 missing" );
			if ( line is null ) failures++;
			var json = (string)source.GetType().GetMethod( "StringBucket" )!.Invoke( source, ["en", 1198919 >> shift] )!;
			Console.WriteLine( $"bucket json {json.Length} chars: {json[..Math.Min( 160, json.Length )]}..." );
		}

		// ---- quests, scenes, journals ----
		string[] Pick( string ext, int n ) => files.Where( f => f.EndsWith( ext, StringComparison.OrdinalIgnoreCase ) ).Take( n ).ToArray();
		var sets = new (string Kind, string[] Paths, Func<string, string> Gen)[]
		{
			("quest", all ? files.Where( f => f.EndsWith( ".w2quest" ) || f.EndsWith( ".w2phase" ) ).ToArray() : [.. files.Where( f => f.EndsWith( ".w2quest" ) && f.Contains( "q001" ) ).Take( 1 ), .. Pick( ".w2quest", 2 ), .. Pick( ".w2phase", 2 )], p => Call( "Quest", p, Read( p ) )),
			("scene", all ? files.Where( f => f.EndsWith( ".w2scene" ) ).ToArray() : [.. Pick( ".w2scene", 3 ), .. files.Where( f => f.EndsWith( ".w2scene" ) && f.Contains( "q001" ) ).Take( 2 )], p => Call( "Scene", p, Read( p ) )),
			("journal", all ? files.Where( f => f.EndsWith( ".journal" ) ).ToArray() : [.. Pick( ".journal", 2 ), .. files.Where( f => f.EndsWith( ".journal" ) && f.Contains( "quests" ) ).Take( 2 )], p => Call( "Journal", Read( p ) )),
		};
		var enTable = Activator.CreateInstance( stringsType, "en", Content0 )!;
		var enAll = new Dictionary<string, string>();
		for ( var b = 0; b <= maxBucket; b++ )
			foreach ( var kv in (Dictionary<string, string>)stringsType.GetMethod( "Bucket" )!.Invoke( enTable, [b] )! ) enAll[kv.Key] = kv.Value;
		long strRefs = 0, strHits = 0;
		void CountStr( JsonElement e )
		{
			switch ( e.ValueKind )
			{
				case JsonValueKind.Object:
					foreach ( var p in e.EnumerateObject() )
					{
						if ( p.Name == "str" && p.Value.ValueKind == JsonValueKind.Number && p.Value.GetUInt32() != 0 ) { strRefs++; if ( enAll.ContainsKey( p.Value.GetUInt32().ToString() ) ) strHits++; }
						else CountStr( p.Value );
					}
					break;
				case JsonValueKind.Array:
					foreach ( var x in e.EnumerateArray() ) CountStr( x );
					break;
			}
		}

		foreach ( var (kind, paths, gen) in sets )
		{
			long total = 0;
			var biggestSize = 0;
			var biggestPath = "";
			var bad = 0;
			sw.Restart();
			foreach ( var p in paths )
			{
				try
				{
					var json = gen( p );
					using ( var parsed = JsonDocument.Parse( json ) ) { if ( kind != "quest" ) CountStr( parsed.RootElement ); }
					total += json.Length;
					if ( json.Length > biggestSize ) { biggestSize = json.Length; biggestPath = p; }
					if ( !all ) Console.WriteLine( $"  {kind} {p}: {json.Length / 1024.0:N1} KiB  {json[..Math.Min( 200, json.Length )]}..." );
				}
				catch ( Exception e )
				{
					bad++;
					if ( bad <= 5 ) Console.WriteLine( $"FAIL {kind} {p}: {( e is TargetInvocationException t ? t.InnerException?.Message : e.Message )}" );
				}
			}

			failures += bad;
			Console.WriteLine( $"{kind,-8} {paths.Length,5} files, {bad} failures, {total / 1024.0 / 1024.0,7:N2} MiB json, mean {total / Math.Max( 1, paths.Length - bad ) / 1024.0:N1} KiB, largest {biggestSize / 1024.0:N0} KiB ({biggestPath}), {sw.Elapsed.TotalSeconds:N1} s" );
		}

		Console.WriteLine( $"string refs in scene/journal json: {strRefs}, resolve in the en buckets: {strHits} ({( strRefs == 0 ? 0 : 100.0 * strHits / strRefs ):N1} %)" );
		Console.WriteLine( failures == 0 ? "data-check: all OK" : $"data-check: {failures} failures" );
		return failures == 0 ? 0 : 1;
	}
}
