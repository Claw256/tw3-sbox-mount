using System.Text;
using Tw3.Archive;
using Tw3.CR2W;
using Tw3.Formats;

/// <summary>Offline checks for quests, phases, journals, scenes and community spawn sets (W2Quest, W2Scene): schema survey, sweep and dumps.</summary>
static partial class QuestProbe
{
	const string Bundles = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles";

	public static int Run( string[] args )
	{
		Console.OutputEncoding = Encoding.UTF8;
		switch ( args[0] )
		{
			case "quest-survey": return args.Length < 2 ? Usage() : Survey( args[1], args.Length > 2 ? args[2] : "" );
			case "quest-sweep": return Sweep( args.Length > 1 ? args[1] : "all" );
			case "quest-show": return args.Length < 2 ? Usage() : Show( args[1] );
			case "quest-scenes": return Scenes();
			case "quest-links": return Links();
			case "quest-journals": return Journals();
			case "quest-comms": return Comms();
			case "quest-strings": return StringLinks();
			case "quest-scene": return args.Length < 2 ? Usage() : ShowScene( args[1] );
			case "quest-journal": return args.Length < 2 ? Usage() : ShowJournal( args[1] );
			case "quest-comm": return args.Length < 2 ? Usage() : ShowComm( args[1] );
			case "quest-all": return Sweep( "all" ) | Scenes() | Journals() | Comms();
			case "quest-trailers": return args.Length < 3 ? Usage() : Trailers( args[1], args[2] );
			default: return Usage();
		}
	}

	static int Usage()
	{
		Console.Error.WriteLine( "quest-sweep [quest|phase|all]  parse every .w2quest/.w2phase, check references, print block/socket/script histograms\n" +
			"quest-show <path>                 graph of one quest or phase: blocks, connections, scripts, facts\n" +
			"quest-scenes                      parse every .w2scene (sections, flow, events, strings), print histograms\n" +
			"quest-links                       cross-file checks: scene/phase sockets, journal paths, scene references\n" +
			"quest-journals                    parse every .journal, print the entry type histogram\n" +
			"quest-comms                       parse every .w2comm (spawn sets), print counts and initializer types\n" +
			"quest-strings                     resolve every scene and journal string id against br/en .w3strings\n" +
			"quest-scene|quest-journal|quest-comm <path>   dump one file\n" +
			"quest-all                         the four sweeps in a row (exit code 0 only when all pass)\n" +
			"quest-survey <ext> [pathFilter]  property schema per chunk type (raw values, trailers) over every file with the extension" );
		return 2;
	}

	static void Walk( Cr2wFile f, Cr2wValue v, string path, Dictionary<string, int> schema )
	{
		switch ( v )
		{
			case Cr2wStruct s:
				foreach ( var fld in s.Fields )
				{
					var p = path + "." + fld.Name + ":" + fld.TypeName;
					schema[p] = schema.GetValueOrDefault( p ) + 1;
					Walk( f, fld.Value, p, schema );
				}
				break;
			case Cr2wArray a:
				foreach ( var it in a.Items ) Walk( f, it, path + "[]", schema );
				break;
			case Cr2wRaw r:
				schema[path + " RAW"] = schema.GetValueOrDefault( path + " RAW" ) + 1;
				break;
		}
	}

	static int Survey( string ext, string filter )
	{
		using var index = BundleIndex.Open( Bundles );
		var perType = new SortedDictionary<string, Dictionary<string, int>>();
		var typeCount = new Dictionary<string, int>();
		var trailer = new Dictionary<string, int>();
		var fail = 0;
		var files = 0;
		foreach ( var (path, e) in index.Files )
		{
			if ( !path.EndsWith( ext, StringComparison.OrdinalIgnoreCase ) || !path.Contains( filter, StringComparison.OrdinalIgnoreCase ) ) continue;
			files++;
			try
			{
				var f = Cr2wFile.Parse( index.Read( path ) );
				foreach ( var c in f.Chunks )
				{
					var tree = Cr2wReader.ReadChunk( f, c, out var end );
					typeCount[c.TypeName] = typeCount.GetValueOrDefault( c.TypeName ) + 1;
					if ( end != c.DataOffset + c.DataSize ) trailer[c.TypeName] = trailer.GetValueOrDefault( c.TypeName ) + 1;
					if ( !perType.TryGetValue( c.TypeName, out var sch ) ) perType[c.TypeName] = sch = new();
					Walk( f, tree, "", sch );
				}
			}
			catch ( Exception ex ) { fail++; if ( fail < 5 ) Console.WriteLine( $"FAIL {path}: {ex.Message}" ); }
		}
		Console.WriteLine( $"{files} files, {fail} failures" );
		foreach ( var (t, sch) in perType )
		{
			Console.WriteLine( $"## {t}  chunks={typeCount[t]}  withTrailer={trailer.GetValueOrDefault( t )}" );
			foreach ( var (p, n) in sch.OrderBy( x => x.Key ) ) Console.WriteLine( $"   {n,7} {p}" );
		}
		return 0;
	}

	// quest-trailers <ext> <chunkType>: trailer length histogram and the largest few examples (file, chunk, hex)
	static int Trailers( string ext, string type )
	{
		using var index = BundleIndex.Open( Bundles );
		var hist = new SortedDictionary<int, int>();
		var best = new List<(int len, string path, int chunk)>();
		foreach ( var (path, e) in index.Files )
		{
			if ( !path.EndsWith( ext, StringComparison.OrdinalIgnoreCase ) ) continue;
			var f = Cr2wFile.Parse( index.Read( path ) );
			for ( var i = 0; i < f.Chunks.Count; i++ )
			{
				var c = f.Chunks[i];
				if ( c.TypeName != type ) continue;
				Cr2wReader.ReadChunk( f, c, out var end );
				var left = c.DataOffset + c.DataSize - end;
				hist[left] = hist.GetValueOrDefault( left ) + 1;
				if ( left > 4 ) best.Add( (left, path, i) );
			}
		}
		foreach ( var (l, n) in hist.Take( 40 ) ) Console.WriteLine( $"trailer {l,6}: {n}" );
		foreach ( var (l, p, i) in best.OrderBy( b => b.len ).Take( 6 ) )
		{
			Console.WriteLine( $"{l} {p} chunk {i}" );
			var f = Cr2wFile.Parse( index.Read( p ) );
			var c = f.Chunks[i];
			Cr2wReader.ReadChunk( f, c, out var end );
			Console.WriteLine( "   " + string.Join( " ", f.Data.Skip( end ).Take( c.DataOffset + c.DataSize - end ).Select( b => $"{b:X2}" ) ) );
			Console.WriteLine( "   names: " + string.Join( " ", f.Names.Select( ( n, k ) => $"{k}={n}" ) ) );
		}
		return 0;
	}

	static string Bundle( BundleIndex index, string path ) => index.TryGet( path, out _ ) ? "" : " (MISSING)";

	static void Top( string title, Dictionary<string, int> d, int n )
	{
		Console.WriteLine( $"-- {title} ({d.Count} distinct)" );
		foreach ( var (k, v) in d.OrderByDescending( x => x.Value ).ThenBy( x => x.Key ).Take( n ) ) Console.WriteLine( $"   {v,7}  {k}" );
	}

	static void Bump( Dictionary<string, int> d, string k ) => d[k] = d.GetValueOrDefault( k ) + 1;

	static int Sweep( string which )
	{
		using var index = BundleIndex.Open( Bundles );
		var exts = which switch { "quest" => new[] { ".w2quest" }, "phase" => new[] { ".w2phase" }, _ => new[] { ".w2quest", ".w2phase" } };
		var blocks = new Dictionary<string, int>();
		var objects = new Dictionary<string, int>();
		var sockets = new Dictionary<string, int>();
		var inputs = new Dictionary<string, int>();
		var funcs = new Dictionary<string, int>();
		var variantTypes = new Dictionary<string, int>();
		var facts = new Dictionary<string, int>();
		var compares = new Dictionary<string, int>();
		var problems = new Dictionary<string, int>();
		var rawTypes = new Dictionary<string, int>();
		var noOut = new Dictionary<string, int>();
		var orphans = new Dictionary<string, int>();
		var missingPhases = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		var missingScenes = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		var phaseRefs = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		var sceneRefs = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		int notes = 0, files = 0, failures = 0, connections = 0, graphs = 0, embedded = 0, rawParams = 0, unresolvedHandles = 0, edgeless = 0;
		foreach ( var (path, _) in index.Files.OrderBy( x => x.Key, StringComparer.Ordinal ) )
		{
			if ( !exts.Any( e => path.EndsWith( e, StringComparison.OrdinalIgnoreCase ) ) ) continue;
			files++;
			try
			{
				var q = W2Quest.Parse( index.Read( path ) );
				graphs += q.Graphs.Count;
				notes += q.Notes.Count;
				embedded += q.Graphs.Count( g => g.OwnerBlock >= 0 );
				foreach ( var p in q.Problems ) { Bump( problems, p.Length > 60 ? p[..60] : p ); if ( problems.Count < 4 ) Console.WriteLine( $"PROBLEM {path}: {p}" ); }
				var hasIncoming = q.Blocks.Values.SelectMany( x => x.Connections ).Select( c => c.TargetBlock ).ToHashSet();
				foreach ( var b in q.Blocks.Values )
				{
					Bump( blocks, b.TypeName );
					if ( b.Connections.Count == 0 && b.TypeName is not ("CQuestEndBlock" or "CQuestPhaseOutputBlock") ) Bump( noOut, b.TypeName );
					if ( b.Connections.Count == 0 && !hasIncoming.Contains( b.ChunkIndex ) && b.TypeName is not ("CQuestPhaseOutputBlock" or "CCommentGraphBlock" or "CDescriptionGraphBlock") ) Bump( orphans, b.TypeName );
					foreach ( var c in b.Connections ) { Bump( sockets, c.Socket ); Bump( inputs, c.InputName ); connections++; }
					if ( b.FunctionName is { } fn ) Bump( funcs, fn );
					foreach ( var pr in b.Parameters ) { Bump( variantTypes, pr.Value.TypeName + ( pr.Value.Value is null ? " RAW" : "" ) ); if ( pr.Value.Value is null ) { rawParams++; Bump( rawTypes, pr.Value.TypeName ); } }
					if ( b.PhasePath is { } pp ) { phaseRefs.Add( pp ); if ( !index.TryGet( pp, out _ ) ) missingPhases.Add( pp ); }
					if ( b.ScenePath is { } sp ) { sceneRefs.Add( sp ); if ( !index.TryGet( sp, out _ ) ) missingScenes.Add( sp ); }
					if ( b.TypeName == "CQuestPhaseBlock" && b.PhasePath is null && b.EmbeddedGraph < 0 ) unresolvedHandles++;
					if ( b.Connections.Count == 0 && b.TypeName is not ("CQuestEndBlock" or "CQuestPhaseOutputBlock") ) edgeless++;
				}
				foreach ( var o in q.Objects.Values ) Bump( objects, o.TypeName );
				foreach ( var fu in q.Facts ) { Bump( facts, fu.Kind ); if ( fu.Kind != "set" ) Bump( compares, fu.Compare ); }
			}
			catch ( Exception ex ) { failures++; if ( failures < 6 ) Console.WriteLine( $"FAIL {path}: {ex.Message}" ); }
		}
		Console.WriteLine( $"{files} files, {failures} parse failures, {graphs} graphs ({embedded} embedded), {blocks.Values.Sum()} blocks, {connections} connections, {objects.Values.Sum()} objects" );
		Console.WriteLine( $"problems: {problems.Values.Sum()} (resolved notes: {notes}); undecoded script params: {rawParams}; phase blocks with neither phase nor embedded graph: {unresolvedHandles}; blocks without outputs (other than end/output): {edgeless}" );
		Console.WriteLine( $"phase paths referenced {phaseRefs.Count} (missing from bundles: {missingPhases.Count}); scene paths referenced {sceneRefs.Count} (missing: {missingScenes.Count})" );
		foreach ( var m in missingPhases.Take( 3 ) ) Console.WriteLine( "   missing phase: " + m );
		foreach ( var m in missingScenes.Take( 3 ) ) Console.WriteLine( "   missing scene: " + m );
		Top( "problems", problems, 10 );
		Top( "block types", blocks, 100 );
		Top( "non-block object types", objects, 60 );
		Top( "output socket names", sockets, 25 );
		Top( "input socket names", inputs, 25 );
		Top( "script functions", funcs, 25 );
		Top( "script parameter value types", variantTypes, 20 );
		Top( "undecoded script parameter types", rawTypes, 20 );
		Top( "blocks with no output connection, by type", noOut, 15 );
		Top( "blocks with neither input nor output, by type", orphans, 15 );
		Top( "fact uses", facts, 10 );
		Top( "fact compare functions", compares, 10 );
		return failures == 0 && problems.Count == 0 ? 0 : 1;
	}

	static int Show( string path )
	{
		using var index = BundleIndex.Open( Bundles );
		var q = W2Quest.Parse( index.Read( path ) );
		Console.WriteLine( $"{q.Kind}: {q.Graphs.Count} graphs, {q.Blocks.Count} blocks, {q.Objects.Count} objects, root graph chunk {q.RootGraph}" );
		foreach ( var g in q.Graphs )
		{
			Console.WriteLine( $"graph chunk {g.ChunkIndex}" + ( g.OwnerBlock >= 0 ? $" (embedded in block {g.OwnerBlock})" : " (root)" ) );
			foreach ( var bi in g.Blocks )
			{
				var b = q.Blocks[bi];
				Console.WriteLine( $"  [{b.ChunkIndex}] {b.TypeName} \"{b.Label}\" {b.Guid}" + ( b.PhasePath is not null ? $" phase={b.PhasePath}" : "" ) + ( b.ScenePath is not null ? $" scene={b.ScenePath}" : "" ) + ( b.FunctionName is not null ? $" fn={b.FunctionName}({string.Join( ", ", b.Parameters.Select( p => p.Name + "=" + p.Value ) )})" : "" ) );
				foreach ( var c in b.Connections ) Console.WriteLine( $"      {c.Socket,-10} -> [{c.TargetBlock}].{c.InputName}" );
				foreach ( var o in b.Objects.Select( i => q.Objects[i] ) ) Console.WriteLine( o.TypeName == "CJournalPath" ? $"      journal path [{o.ChunkIndex}]: " + string.Join( " > ", q.JournalPath( o.ChunkIndex ).Select( st => st.Guid + ( st.Resource is null ? "" : "@" + st.Resource ) ) ) : "" +  $"      object [{o.ChunkIndex}] {o.TypeName}" + ( o.Properties.Fields.Count > 0 ? "  " + string.Join( " ", o.Properties.Fields.Where( f => f.Value is Tw3.CR2W.Cr2wScalar ).Take( 5 ).Select( f => f.Name + "=" + ( ( Tw3.CR2W.Cr2wScalar )f.Value ).Text + ( ( Tw3.CR2W.Cr2wScalar )f.Value ).Integer ) ) : "" ) );
			}
		}
		foreach ( var fu in q.Facts ) Console.WriteLine( $"fact {fu.Kind} {fu.FactId} {fu.Compare} {fu.Value}" );
		return 0;
	}
}
