using Tw3.Archive;
using Tw3.CR2W;
using Tw3.Formats;

/// <summary>quest-scenes, quest-journals, quest-comms, quest-strings and the single-file dumps (scene, journal, comm).</summary>
static partial class QuestProbe
{
	const string Content0 = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0";

	static IEnumerable<string> PathsWith( BundleIndex index, string ext ) =>
		index.Files.Keys.Where( p => p.EndsWith( ext, StringComparison.OrdinalIgnoreCase ) ).OrderBy( p => p, StringComparer.Ordinal );

	static int Scenes()
	{
		using var index = BundleIndex.Open( Bundles );
		var sections = new Dictionary<string, int>();
		var elements = new Dictionary<string, int>();
		var nodes = new Dictionary<string, int>();
		var events = new Dictionary<string, int>();
		var eventProps = new Dictionary<string, int>();
		var edgeLabels = new Dictionary<string, int>();
		var objects = new Dictionary<string, int>();
		var actions = new Dictionary<string, int>();
		var funcs = new Dictionary<string, int>();
		var variantRaw = new Dictionary<string, int>();
		var problems = new Dictionary<string, int>();
		var voicetags = new HashSet<string>( StringComparer.Ordinal );
		var strings = new List<uint>();
		long edges = 0, backRef = 0, evTotal = 0, evInfos = 0, evGuidMatch = 0, evNoGuid = 0, files = 0, failures = 0, noInput = 0, noOutput = 0, lines = 0, choiceLines = 0, cutscenes = 0, scriptParams = 0, scriptRaw = 0;
		long linesWithStringId = 0, noVariant = 0, variantsTotal = 0;
		var paths = new List<(string path, W2Scene scene)>();
		foreach ( var path in PathsWith( index, ".w2scene" ) )
		{
			files++;
			try
			{
				var s = W2Scene.Parse( index.Read( path ) );
				foreach ( var p in s.Problems ) { Bump( problems, p.Length > 70 ? p[..70] : p ); if ( problems.Count < 5 ) Console.WriteLine( $"PROBLEM {path}: {p}" ); }
				var byChunk = s.Nodes.ToDictionary( x => x.ChunkIndex );
				var secByChunk = s.Sections.ToDictionary( x => x.ChunkIndex );
				if ( !s.Inputs.Any() ) noInput++;
				if ( !s.Outputs.Any() ) noOutput++;
				foreach ( var sec in s.Sections )
				{
					Bump( sections, sec.TypeName );
					if ( sec.CutscenePath is not null ) cutscenes++;
					if ( sec.Variants.Count == 0 ) noVariant++;
					variantsTotal += sec.Variants.Count;
					foreach ( var e in sec.Elements )
					{
						Bump( elements, e.TypeName );
						if ( e.TypeName == "CStorySceneLine" ) { lines++; if ( e.StringId != 0 ) linesWithStringId++; if ( e.VoiceTag.Length > 0 ) voicetags.Add( e.VoiceTag ); }
					}
					if ( sec.Choice is { } ch ) { foreach ( var l in ch.Lines ) { choiceLines++; if ( l.Action.Length > 0 ) Bump( actions, l.Action ); } }
					evTotal += sec.Events.Count;
					evInfos += sec.EventInfos.Count;
					var guids = sec.Events.Select( e => e.Guid ).ToHashSet();
					foreach ( var (g, _) in sec.EventInfos ) if ( guids.Contains( g ) ) evGuidMatch++;
					foreach ( var e in sec.Events )
					{
						Bump( events, e.ClassName );
						if ( e.Guid.Length == 0 ) evNoGuid++;
						foreach ( var fld in e.Properties.Fields ) Bump( eventProps, e.ClassName + "." + fld.Name );
					}
				}
				foreach ( var nd in s.Nodes )
				{
					Bump( nodes, nd.TypeName );
					if ( nd.FunctionName is { } fn ) { Bump( funcs, fn ); foreach ( var pr in nd.Parameters ) { scriptParams++; if ( pr.Value.Value is null ) { scriptRaw++; Bump( variantRaw, pr.Value.TypeName ); } } }
				}
				foreach ( var o in s.Objects.Values ) Bump( objects, o.TypeName );
				foreach ( var e in s.Edges )
				{
					edges++;
					Bump( edgeLabels, e.Label.StartsWith( "output" ) ? "output N" : e.Label );
					var linked = byChunk.TryGetValue( e.To, out var tn ) ? tn.Linked : secByChunk[e.To].Linked;
					if ( linked.Contains( e.From ) ) backRef++;
				}
				foreach ( var r in s.Strings() ) strings.Add( r.StringId );
				paths.Add( (path, s) );
			}
			catch ( Exception ex ) { failures++; if ( failures < 6 ) Console.WriteLine( $"FAIL {path}: {ex.Message}" ); }
		}

		Console.WriteLine( $"{files} scenes, {failures} parse failures, problems {problems.Values.Sum()}" );
		Console.WriteLine( $"sections {sections.Values.Sum()}, variants {variantsTotal} (sections without a variant {noVariant}), flow nodes {nodes.Values.Sum()}, flow edges {edges} ({backRef} have the source in the target's linkedElements)" );
		Console.WriteLine( $"scenes without an input node {noInput}, without an output node {noOutput}; cutscene sections with a cutscene path {cutscenes}" );
		Console.WriteLine( $"lines {lines} (with a string id {linesWithStringId}), choice lines {choiceLines}, distinct voice tags {voicetags.Count}, string refs {strings.Count} ({strings.Distinct().Count()} distinct)" );
		Console.WriteLine( $"events {evTotal} in section trailers, event infos {evInfos}, infos whose guid has an event in the same section {evGuidMatch}, events without a GUID property {evNoGuid}" );
		Console.WriteLine( $"script steps parameters {scriptParams} (undecoded {scriptRaw})" );
		Top( "problems", problems, 10 );
		Top( "section types", sections, 10 );
		Top( "element types", elements, 10 );
		Top( "flow node types", nodes, 10 );
		Top( "edge labels", edgeLabels, 12 );
		Top( "event classes", events, 80 );
		Top( "choice line actions", actions, 30 );
		Top( "scene script functions", funcs, 20 );
		Top( "undecoded script value types", variantRaw, 10 );
		Top( "helper object types (conditions)", objects, 40 );

		// How each event class's properties look (top 40).
		Top( "event property names (class.property)", eventProps, 60 );
		return failures == 0 && problems.Count == 0 ? 0 : 1;
	}

	static int Journals()
	{
		using var index = BundleIndex.Open( Bundles );
		var types = new Dictionary<string, int>();
		var problems = new Dictionary<string, int>();
		long files = 0, failures = 0, entries = 0, texts = 0, paths = 0, maxDepth = 0, copies = 0;
		var ids = new HashSet<uint>();
		var rootTypes = new Dictionary<string, int>();
		foreach ( var path in PathsWith( index, ".journal" ) )
		{
			files++;
			try
			{
				var j = W2Journal.Parse( index.Read( path ) );
				foreach ( var p in j.Problems ) { Bump( problems, p.Length > 70 ? p[..70] : p ); if ( problems.Count < 5 ) Console.WriteLine( $"PROBLEM {path}: {p}" ); }
				copies += j.Notes.Count;
				Bump( rootTypes, j.Root.TypeName );
				foreach ( var e in j.All() ) { Bump( types, e.TypeName ); entries++; foreach ( var t in e.Texts ) { texts++; ids.Add( t.StringId ); } }
				paths += j.Paths.Count;
				maxDepth = Math.Max( maxDepth, Depth( j.Root ) );
			}
			catch ( Exception ex ) { failures++; if ( failures < 6 ) Console.WriteLine( $"FAIL {path}: {ex.Message}" ); }
		}
		Console.WriteLine( $"{files} journals, {failures} parse failures, problems {problems.Values.Sum()}, entries {entries}, localized strings {texts} ({ids.Count} distinct), path chains {paths}, max depth {maxDepth}, entries whose parentGuid differs from the parent's guid (copies) {copies}" );
		Top( "problems", problems, 10 );
		Top( "root entry types", rootTypes, 20 );
		Top( "entry types", types, 60 );
		return failures == 0 && problems.Count == 0 ? 0 : 1;
	}

	static int Depth( JournalEntry e ) => 1 + ( e.Children.Count == 0 ? 0 : e.Children.Max( Depth ) );

	static int Comms()
	{
		using var index = BundleIndex.Open( Bundles );
		var inits = new Dictionary<string, int>();
		var problems = new Dictionary<string, int>();
		long files = 0, failures = 0, entries = 0, entities = 0, phases = 0, timetables = 0, withTemplate = 0, templatesMissing = 0;
		var templates = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		var missing = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		foreach ( var path in PathsWith( index, ".w2comm" ) )
		{
			files++;
			try
			{
				var c = W2Community.Parse( index.Read( path ) );
				foreach ( var p in c.Problems ) Bump( problems, p );
				entries += c.Entries.Count;
				timetables += c.Timetables.Count;
				foreach ( var e in c.Entries )
				{
					phases += e.Phases.Count;
					foreach ( var en in e.Entities )
					{
						entities++;
						if ( en.TemplatePath is { } tp ) { withTemplate++; templates.Add( tp ); if ( !index.TryGet( tp, out _ ) ) missing.Add( tp ); }
						foreach ( var i in en.Initializers ) Bump( inits, i.TypeName );
					}
					foreach ( var ph in e.Phases ) foreach ( var i in ph.Initializers ) Bump( inits, i.TypeName );
				}
			}
			catch ( Exception ex ) { failures++; if ( failures < 6 ) Console.WriteLine( $"FAIL {path}: {ex.Message}" ); }
		}
		templatesMissing = missing.Count;
		Console.WriteLine( $"{files} spawn sets, {failures} parse failures, problems {problems.Values.Sum()}, table rows {entries}, entities {entities} (with template {withTemplate}), story-phase entries {phases}, timetables {timetables}" );
		Console.WriteLine( $"distinct entity templates {templates.Count}, not found in bundles {templatesMissing}" );
		foreach ( var m in missing.Take( 3 ) ) Console.WriteLine( "   missing: " + m );
		Top( "problems", problems, 10 );
		Top( "initializer types", inits, 40 );
		return failures == 0 && problems.Count == 0 ? 0 : 1;
	}

	/// <summary>Resolves every string id of scenes and journals against br (plain ids) and en (ids through the inferred id key).</summary>
	static int StringLinks()
	{
		var br = W3Strings.Load( System.IO.Path.Combine( Content0, "br.w3strings" ) );
		var en = W3Strings.Load( System.IO.Path.Combine( Content0, "en.w3strings" ) );
		var r = en.InferIdKey( br );
		Console.WriteLine( $"en id key {en.IdKey:X8} ({r.Agree} of {r.Shared} key rows agree); br plain ids {br.Entries.Count}, en {en.Entries.Count}" );
		using var index = BundleIndex.Open( Bundles );
		long sceneIds = 0, sceneBr = 0, sceneEn = 0, sceneZero = 0;
		long journalIds = 0, journalBr = 0, journalEn = 0;
		var sample = new List<string>();
		var perKind = new Dictionary<string, (int total, int inBr, int inEn)>();
		var misses = new List<string>();
		foreach ( var path in PathsWith( index, ".w2scene" ) )
		{
			var s = W2Scene.Parse( index.Read( path ) );
			foreach ( var x in s.Strings() )
			{
				sceneIds++;
				var k = perKind.GetValueOrDefault( x.Kind );
				perKind[x.Kind] = (k.total + 1, k.inBr + ( br.Contains( x.StringId ) ? 1 : 0 ), k.inEn + ( en.GetReal( x.StringId ) is not null ? 1 : 0 ));
				if ( br.Contains( x.StringId ) ) sceneBr++; else if ( misses.Count < 5 ) misses.Add( $"{path} {x.Kind} {x.StringId}" );
				if ( en.GetReal( x.StringId ) is { } text )
				{
					sceneEn++;
					if ( sample.Count < 6 && x.Kind == "line" && text.Length > 0 && sample.Count( q => q.StartsWith( x.VoiceTag ) ) == 0 ) sample.Add( $"{x.VoiceTag} [{x.StringId}] {text[..Math.Min( 60, text.Length )]}" );
				}
			}
			sceneZero += s.Sections.SelectMany( q => q.Elements ).Count( e => e.TypeName == "CStorySceneLine" && e.StringId == 0 );
		}
		foreach ( var path in PathsWith( index, ".journal" ) )
		{
			var j = W2Journal.Parse( index.Read( path ) );
			foreach ( var e in j.All() )
				foreach ( var t in e.Texts )
				{
					journalIds++;
					if ( br.Contains( t.StringId ) ) journalBr++;
					if ( en.GetReal( t.StringId ) is not null ) journalEn++;
				}
		}
		Console.WriteLine( $"scene string refs {sceneIds}: found as real ids in br {sceneBr}, in en through the id key {sceneEn}; dialogue lines with string id 0: {sceneZero}" );
		Console.WriteLine( $"journal string refs {journalIds}: br {journalBr}, en {journalEn}" );
		foreach ( var (kind, v) in perKind ) Console.WriteLine( $"   {kind,-8} refs {v.total,6}  in br {v.inBr,6}  in en {v.inEn,6}" );
		foreach ( var m in misses ) Console.WriteLine( "   not in br: " + m );
		foreach ( var s in sample ) Console.WriteLine( "   sample en: " + s );
		return 0;
	}

	static int ShowScene( string path )
	{
		using var index = BundleIndex.Open( Bundles );
		var s = W2Scene.Parse( index.Read( path ) );
		Console.WriteLine( $"scene id {s.SceneId}: {s.Sections.Count} sections, {s.Nodes.Count} nodes, {s.Edges.Count} edges, {s.Actors.Count} actors, {s.Dialogsets.Count} dialogsets, {s.CameraCount} cameras, {s.PropCount} props, {s.LightCount} lights" );
		foreach ( var a in s.Actors ) Console.WriteLine( $"  actor {a.Id} tags=[{string.Join( ",", a.Tags )}] template={a.TemplatePath}" );
		foreach ( var vt in s.VoicetagMappings ) Console.WriteLine( $"  voicetag {vt.VoiceTag}" );
		foreach ( var n in s.Nodes ) Console.WriteLine( $"  node [{n.ChunkIndex}] {n.TypeName} \"{n.Name}\"" + ( n.FunctionName is not null ? $" fn={n.FunctionName}({string.Join( ", ", n.Parameters.Select( p => p.Name + "=" + p.Value ) )})" : "" ) );
		foreach ( var sec in s.Sections )
		{
			Console.WriteLine( $"  section [{sec.ChunkIndex}] {sec.TypeName} #{sec.SectionId} \"{sec.Name}\" next={sec.Next} gameplay={sec.IsGameplay}" + ( sec.CutscenePath is not null ? $" cutscene={sec.CutscenePath}" : "" ) + $" variants={sec.Variants.Count} events={sec.Events.Count}" );
			foreach ( var e in sec.Elements ) Console.WriteLine( $"      {e.TypeName} {e.ElementId} voice={e.VoiceTag} to={e.SpeakingTo} string={e.StringId} dur={e.Duration}" );
			if ( sec.Choice is { } c ) foreach ( var l in c.Lines ) Console.WriteLine( $"      choice -> [{l.Next}] string={l.StringId} action={l.Action} cond={l.Condition} memos={string.Join( ",", l.Memos.Select( m => m.FactId + "=" + m.Value ) )}" );
			foreach ( var ev in sec.Events.Take( 6 ) ) Console.WriteLine( $"      event {ev.ClassName} {ev.Guid} " + ScriptValue.Summarize( ev.Properties ) );
		}
		foreach ( var e in s.Edges ) Console.WriteLine( $"  edge {e.From} -> {e.To} {e.Label}" );
		return 0;
	}

	static int ShowJournal( string path )
	{
		using var index = BundleIndex.Open( Bundles );
		var j = W2Journal.Parse( index.Read( path ) );
		void Print( JournalEntry e, string indent )
		{
			Console.WriteLine( $"{indent}{e.TypeName} {e.BaseName} order={e.Order} index={e.Index} guid={e.Guid} script={e.ScriptId} " + string.Join( " ", e.Texts.Select( t => t.Property + "#" + t.StringId ) ) );
			foreach ( var c in e.Children ) Print( c, indent + "  " );
		}
		Print( j.Root, "" );
		foreach ( var (k, v) in j.Paths ) Console.WriteLine( $"path chunk {k}: " + string.Join( " > ", v.Select( x => x.Guid + ( x.Resource is null ? "" : "@" + x.Resource ) ) ) );
		return 0;
	}

	static int ShowComm( string path )
	{
		using var index = BundleIndex.Open( Bundles );
		var c = W2Community.Parse( index.Read( path ) );
		foreach ( var e in c.Entries )
		{
			Console.WriteLine( $"entry {e.EntryId} {e.Guid} {e.Comment}" );
			foreach ( var en in e.Entities ) Console.WriteLine( $"  entity {en.TemplatePath} app=[{string.Join( ",", en.Appearances )}] tags=[{string.Join( ",", en.SpawnTags )}] inits=[{string.Join( ",", en.Initializers.Select( i => i.TypeName ) )}]" );
			foreach ( var p in e.Phases ) Console.WriteLine( $"  phase tags=[{string.Join( ",", p.PhaseTags )}] spawnPoints=[{string.Join( ",", p.SpawnPointTags )}] timetable={p.TimetableName} slots={p.SpawnTimetable.Count} inits=[{string.Join( ",", p.Initializers.Select( i => i.TypeName ) )}]" );
		}
		foreach ( var t in c.Timetables ) Console.WriteLine( $"timetable {t.Name}: {t.Slots.Count} slots" );
		return 0;
	}

	/// <summary>Cross-file checks: scene block sockets against the scene's inputs/outputs, phase block inputs against the phase's input blocks, journal paths against the .journal files.</summary>
	static int Links()
	{
		using var index = BundleIndex.Open( Bundles );
		var sceneCache = new Dictionary<string, W2Scene?>( StringComparer.OrdinalIgnoreCase );
		var journalCache = new Dictionary<string, HashSet<string>?>( StringComparer.OrdinalIgnoreCase );
		var phaseCache = new Dictionary<string, HashSet<string>?>( StringComparer.OrdinalIgnoreCase );
		W2Scene? Scene( string p ) { if ( !sceneCache.TryGetValue( p, out var v ) ) sceneCache[p] = v = index.TryGet( p, out _ ) ? W2Scene.Parse( index.Read( p ) ) : null; return v; }
		HashSet<string>? Journal( string p ) { if ( !journalCache.TryGetValue( p, out var v ) ) journalCache[p] = v = index.TryGet( p, out _ ) ? W2Journal.Parse( index.Read( p ) ).All().Select( e => e.Guid ).ToHashSet( StringComparer.OrdinalIgnoreCase ) : null; return v; }
		HashSet<string>? PhaseInputs( string p )
		{
			if ( !phaseCache.TryGetValue( p, out var v ) )
			{
				v = null;
				if ( index.TryGet( p, out _ ) )
				{
					var q = W2Quest.Parse( index.Read( p ) );
					v = q.Root is { } root ? root.Blocks.Select( b => q.Blocks[b] ).Where( b => b.TypeName == "CQuestPhaseInputBlock" ).SelectMany( b => b.Connections.Select( c => c.Socket ).Concat( [""] ) ).ToHashSet() : null;
					// A phase input block's own output socket carries the input's name; blocks without connections still declare one, which the probe cannot read, so only unnamed misses are suspicious.
					foreach ( var b in q.Root!.Blocks.Select( b => q.Blocks[b] ).Where( b => b.TypeName == "CQuestPhaseInputBlock" ) ) v!.Add( b.Label );
				}
				phaseCache[p] = v;
			}
			return v;
		}

		long sceneIn = 0, sceneInOk = 0, sceneOut = 0, sceneOutOk = 0, phaseIn = 0, phaseInOk = 0, jp = 0, jpOk = 0, jpNoRes = 0, jpMissingFile = 0, jpMissingGuid = 0;
		var badIn = new List<string>();
		var inMiss = new Dictionary<string, int>();
		var outMiss = new Dictionary<string, int>();
		var referenced = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		foreach ( var path in PathsWith( index, ".w2quest" ).Concat( PathsWith( index, ".w2phase" ) ) )
		{
			var q = W2Quest.Parse( index.Read( path ) );
			var incoming = q.Blocks.Values.SelectMany( b => b.Connections.Select( c => (c.TargetBlock, c.InputName) ) ).ToLookup( x => x.TargetBlock, x => x.InputName );
			foreach ( var b in q.Blocks.Values )
			{
				if ( b.ScenePath is { } sp && b.TypeName is "CQuestSceneBlock" or "CQuestInteractionDialogBlock" )
				{
					referenced.Add( BundleIndex.NormalizePath( sp ) );
					if ( Scene( sp ) is { } sc )
					{
						var inputs = sc.Inputs.Select( n => n.Name ).ToHashSet();
						var outputs = sc.Outputs.Select( n => n.Name ).ToHashSet();
						foreach ( var inName in incoming[b.ChunkIndex] ) { sceneIn++; if ( inputs.Contains( inName ) ) sceneInOk++; else Bump( inMiss, $"'{inName}' vs {inputs.Count} scene inputs, unnamed one present: {inputs.Contains( "" )}" ); }
						foreach ( var c in b.Connections ) { sceneOut++; if ( outputs.Contains( c.Socket ) ) sceneOutOk++; else Bump( outMiss, $"'{c.Socket}' vs {outputs.Count} scene outputs" ); }
					}
				}
				if ( b.ScenePath is { } sp2 ) referenced.Add( BundleIndex.NormalizePath( sp2 ) );
				if ( b.TypeName == "CQuestPhaseBlock" && b.PhasePath is { } pp && PhaseInputs( pp ) is { } names )
					foreach ( var inName in incoming[b.ChunkIndex] ) { phaseIn++; if ( names.Contains( inName ) ) phaseInOk++; }
			}
			foreach ( var o in q.Objects.Values.Where( x => x.TypeName == "CJournalPath" ) )
			{
				// Only chain heads matter (a tail is reached through its head).
				if ( q.Objects.Values.Any( x => x.TypeName == "CJournalPath" && x.Refs.Contains( o.ChunkIndex ) ) ) continue;
				var steps = q.JournalPath( o.ChunkIndex );
				if ( steps.Count == 0 || steps[0].Resource is null ) { jpNoRes++; continue; }
				jp++;
				// Each step with a resource switches to that .journal; every step's guid is an entry of the journal in force.
				HashSet<string>? guids = null;
				var ok = true;
				foreach ( var st in steps )
				{
					if ( st.Resource is not null ) { guids = Journal( st.Resource ); if ( guids is null ) { jpMissingFile++; ok = false; break; } }
					if ( guids is null || !guids.Contains( st.Guid ) ) { jpMissingGuid++; ok = false; break; }
				}
				if ( ok ) jpOk++;
			}
		}
		var allScenes = PathsWith( index, ".w2scene" ).ToList();
		Console.WriteLine( $"scene blocks: incoming input names found among the scene's input nodes {sceneInOk} of {sceneIn}; outgoing sockets found among the scene's output nodes {sceneOutOk} of {sceneOut}" );
		Top( "scene input names that do not match", inMiss, 8 );
		Top( "scene output sockets that do not match", outMiss, 8 );
		Console.WriteLine( $"phase blocks: incoming input names found among the phase's input blocks {phaseInOk} of {phaseIn}" );
		Console.WriteLine( $"journal paths (chain heads) {jp}: every step's guid found in the referenced .journal {jpOk}, a guid missing {jpMissingGuid}, journal file missing {jpMissingFile}; paths without resource {jpNoRes}" );
		Console.WriteLine( $"scenes in bundles {allScenes.Count}, referenced by a quest/phase scene block {allScenes.Count( p => referenced.Contains( p ) )}" );
		return 0;
	}
}
