using System.Buffers.Binary;
using Tw3.CR2W;

namespace Tw3.Formats;

/// <summary>A voice tag the scene's input maps to an actor slot (CStorySceneVoicetagMapping); the default entry (empty tag) is skipped.</summary>
public sealed record SceneVoicetagMapping( string VoiceTag, bool ActorOptional, bool MustUseContextActor );

/// <summary>A scene actor (CStorySceneActor): <see cref="Id"/> is the name the scene's events use, <see cref="Tags"/> find the entity in the world, <see cref="TemplatePath"/> spawns it when it is missing.</summary>
public sealed record SceneActor( int ChunkIndex, string Id, IReadOnlyList<string> Tags, string? TemplatePath, IReadOnlyList<string> AppearanceFilter, bool DontSearchByVoicetag, bool ForceSpawn );

/// <summary>A slot of a dialogset: where an actor stands and which poses/mimics it uses.</summary>
public sealed record SceneDialogsetSlot( string ActorName, string SlotName, uint SlotNumber, string EmotionalState, string MimicsEmotionalState, string PoseName );

/// <summary>A dialogset instance (CStorySceneDialogsetInstance): named stage layout the sections switch to (<see cref="Path"/> is the .w2dset-like resource path string, empty when absent).</summary>
public sealed record SceneDialogset( int ChunkIndex, string Name, string Path, IReadOnlyList<string> PlacementTag, IReadOnlyList<SceneDialogsetSlot> Slots );

/// <summary>
/// One element of a section (<see cref="TypeName"/>: CStorySceneLine, CStorySceneComment, CStoryScenePauseElement, CStorySceneCutscenePlayer, CStorySceneVideoElement, CStorySceneQuestChoiceLine).
/// <see cref="StringId"/> is the localized-string id (dialogLine / commentText), 0 when the element has none; <see cref="Duration"/> is the approved duration for lines, the pause length for pauses.
/// </summary>
public sealed class SceneElement
{
	public int ChunkIndex { get; init; }
	public string TypeName { get; init; } = "";
	public string ElementId { get; init; } = "";
	public uint StringId { get; init; }
	public string VoiceTag { get; init; } = "";
	public string SpeakingTo { get; init; } = "";
	public float Duration { get; init; }
	public bool IsSilent { get; init; }
	public string SoundEvent { get; init; } = "";
	public Cr2wStruct Properties { get; init; } = new( [] );
}

/// <summary>A fact the game sets when a choice is picked (CFactsDBChoiceMemo).</summary>
public sealed record SceneChoiceMemo( string FactId, long Value );

/// <summary>One selectable line of a choice. <see cref="Next"/> is the chunk it leads to; <see cref="Condition"/> (chunk index, -1 when none) hides the line unless the quest condition holds; <see cref="Action"/> is the choice-line action class (exit, shop, pay, ...).</summary>
public sealed class SceneChoiceLine
{
	public int ChunkIndex { get; init; }
	public uint StringId { get; init; }
	public int Next { get; init; } = -1;
	public int Condition { get; init; } = -1;
	public string Action { get; init; } = "";
	public bool SingleUse { get; init; }
	public bool Emphasis { get; init; }
	public List<SceneChoiceMemo> Memos { get; } = [];
	public Cr2wStruct Properties { get; init; } = new( [] );
}

/// <summary>A choice (CStorySceneChoice): the lines the player picks from, with optional time limit.</summary>
public sealed class SceneChoice
{
	public int ChunkIndex { get; init; }
	public string ElementId { get; init; } = "";
	public List<SceneChoiceLine> Lines { get; } = [];
	public float TimeLimit { get; init; }
	public bool QuestChoice { get; init; }
	public bool Looped { get; init; }
	public Cr2wStruct Properties { get; init; } = new( [] );
}

/// <summary>
/// A timed event of a section (a CStorySceneEvent subclass: camera, animation, lookat, mimic, sound, ...). Events are not chunks: they sit in the trailing bytes of the section chunk
/// (u32 count, then per event u32 size counting itself, u16 class name index, a property list), see docs\QUESTS.md. <see cref="Guid"/> matches an entry of the section's <see cref="SceneSection.EventInfos"/>.
/// </summary>
public sealed record SceneEvent( string ClassName, string Guid, Cr2wStruct Properties );

/// <summary>A locale variant of a section (CStorySceneSectionVariant): per-element durations and the event guids active in it.</summary>
public sealed class SceneVariant
{
	public int ChunkIndex { get; init; }
	public uint Id { get; init; }
	public uint LocaleId { get; init; }
	public List<(string ElementId, float ApprovedDuration)> Elements { get; } = [];
	public List<string> Events { get; } = [];
}

/// <summary>A section: a stretch of dialogue, a cutscene (<see cref="CutscenePath"/>) or a video (<see cref="VideoFile"/>). <see cref="Next"/> is the chunk the flow continues in (-1 when the flow ends or branches through <see cref="Choice"/>).</summary>
public sealed class SceneSection
{
	public int ChunkIndex { get; init; }
	public string TypeName { get; init; } = "";
	public uint SectionId { get; init; }
	public string Name { get; init; } = "";
	public bool IsGameplay { get; init; }
	public bool CanBeSkipped { get; init; }
	public bool IsImportant { get; init; }
	public string DialogsetChangeTo { get; init; } = "";
	public string StreamingAreaTag { get; init; } = "";
	public string? CutscenePath { get; init; }
	public string VideoFile { get; init; } = "";
	public int Next { get; init; } = -1;
	public List<int> Linked { get; } = [];
	public List<SceneElement> Elements { get; } = [];
	public SceneChoice? Choice { get; set; }
	public List<SceneVariant> Variants { get; } = [];
	/// <summary>The section's event list (chunks CStorySceneEventInfo): which event guid belongs to which variant.</summary>
	public List<(string Guid, uint VariantId)> EventInfos { get; } = [];
	public List<SceneEvent> Events { get; } = [];
	public Cr2wStruct Properties { get; init; } = new( [] );
}

/// <summary>A flow control node: Input, Output, Randomizer, FlowCondition, FlowSwitch, LinkHub, Script or a plain link element (see <see cref="SceneEdge"/> for where it leads).</summary>
public sealed class SceneNode
{
	public int ChunkIndex { get; init; }
	public string TypeName { get; init; } = "";
	/// <summary>The input or output name, else the comment, else empty.</summary>
	public string Name { get; init; } = "";
	public List<int> Linked { get; } = [];
	/// <summary>CStorySceneScript only: the script function and its parameters (from the trailing parameter bag).</summary>
	public string? FunctionName { get; init; }
	public List<ScriptParam> Parameters { get; } = [];
	/// <summary>Quest condition chunk of a flow condition (-1 for other nodes).</summary>
	public int Condition { get; init; } = -1;
	public Cr2wStruct Properties { get; init; } = new( [] );
}

/// <summary>A flow edge: chunk <see cref="From"/> leads to chunk <see cref="To"/> (a section or node). <see cref="Label"/> is next, output N, true, false, case, default, link or choice.</summary>
public sealed record SceneEdge( int From, int To, string Label );

/// <summary>A reference to a localized string used by the scene.</summary>
public sealed record SceneStringRef( uint StringId, string Kind, string Section, string ElementId, string VoiceTag );

/// <summary>
/// A decoded .w2scene (CStoryScene). Verified over all 6,222 files (see docs\QUESTS.md): every chunk is read, every pointer resolves, every section trailer is consumed exactly by the event list.
/// Dialogue text is not in the file: <see cref="SceneElement.StringId"/> values index the .w3strings tables (real ids, see W3Strings.GetReal).
/// </summary>
public sealed class W2Scene
{
	public uint SceneId { get; private init; }
	public IReadOnlyList<Cr2wImport> Imports { get; private init; } = [];
	public List<SceneSection> Sections { get; } = [];
	public List<SceneNode> Nodes { get; } = [];
	public List<SceneActor> Actors { get; } = [];
	public List<SceneDialogset> Dialogsets { get; } = [];
	public List<SceneEdge> Edges { get; } = [];
	public List<string> BanksDependency { get; } = [];
	public List<string> SoundEventsOnSkip { get; } = [];
	public List<string> SoundEventsOnEnd { get; } = [];
	public List<SceneVoicetagMapping> VoicetagMappings { get; } = [];
	/// <summary>Conditions, choice actions and other helper chunks reachable from the flow (quest conditions use the same classes as in quest graphs).</summary>
	public Dictionary<int, QuestObject> Objects { get; } = [];
	/// <summary>Chunk counts by class for classes that are neither modelled nor reachable (props, lights, effects, locale mappings, camera definitions are counted inside <see cref="Properties"/>).</summary>
	public Cr2wStruct Properties { get; private init; } = new( [] );
	public int PropCount { get; private set; }
	public int LightCount { get; private set; }
	public int CameraCount { get; private set; }
	public List<string> Problems { get; } = [];

	/// <summary>Chunk index of the first control part reached from each input name; the scene is entered through one of these.</summary>
	public IEnumerable<SceneNode> Inputs => Nodes.Where( n => n.TypeName == "CStorySceneInput" );

	public IEnumerable<SceneNode> Outputs => Nodes.Where( n => n.TypeName == "CStorySceneOutput" );

	public IEnumerable<SceneStringRef> Strings()
	{
		foreach ( var s in Sections )
		{
			foreach ( var e in s.Elements )
				if ( e.StringId != 0 )
					yield return new SceneStringRef( e.StringId, e.TypeName == "CStorySceneLine" ? "line" : e.TypeName == "CStorySceneComment" ? "comment" : "choice", s.Name, e.ElementId, e.VoiceTag );
			if ( s.Choice is { } c )
				foreach ( var l in c.Lines )
					if ( l.StringId != 0 )
						yield return new SceneStringRef( l.StringId, "choice", s.Name, c.ElementId, "" );
		}
	}

	static readonly HashSet<string> SectionTypes = ["CStorySceneSection", "CStorySceneCutsceneSection", "CStorySceneVideoSection"];
	static readonly HashSet<string> ElementTypes = ["CStorySceneLine", "CStorySceneComment", "CStoryScenePauseElement", "CStorySceneCutscenePlayer", "CStorySceneVideoElement", "CStorySceneQuestChoiceLine"];
	static readonly HashSet<string> NodeTypes = ["CStorySceneInput", "CStorySceneOutput", "CStorySceneRandomizer", "CStorySceneFlowCondition", "CStorySceneFlowSwitch", "CStorySceneLinkHub", "CStorySceneScript", "CStorySceneLinkElement"];

	public static W2Scene Parse( byte[] data ) => Parse( Cr2wFile.Parse( data ) );

	public static W2Scene Parse( Cr2wFile f )
	{
		if ( f.Chunks.Count == 0 || f.Chunks[0].TypeName != "CStoryScene" )
			throw new InvalidDataException( "chunk 0 is not a CStoryScene" );

		var n = f.Chunks.Count;
		var trees = new Cr2wStruct[n];
		var ends = new int[n];
		for ( var i = 0; i < n; i++ )
			trees[i] = Cr2wReader.ReadChunk( f, f.Chunks[i], out ends[i] );

		var root = trees[0];
		var scene = new W2Scene { SceneId = (uint)root.Int( "sceneId" ), Imports = f.Imports, Properties = root };
		scene.BanksDependency.AddRange( root.Texts( "banksDependency" ) );
		scene.SoundEventsOnSkip.AddRange( root.Texts( "soundEventsOnSkip" ) );
		scene.SoundEventsOnEnd.AddRange( root.Texts( "soundEventsOnEnd" ) );
		scene.PropCount = root.Ptrs( "sceneProps" ).Count;
		scene.LightCount = root.Ptrs( "sceneLights" ).Count;
		scene.CameraCount = root.Get<Cr2wArray>( "cameraDefinitions" )?.Items.Count ?? 0;

		foreach ( var a in root.Ptrs( "sceneTemplates" ) )
		{
			if ( !Check( scene, f, a, "CStorySceneActor" ) ) continue;
			var t = trees[a];
			scene.Actors.Add( new SceneActor( a, t.Str( "id" ), t.Texts( "actorTags" ), t.Soft( "entityTemplate" ), t.Texts( "appearanceFilter" ), t.Flag( "dontSearchByVoicetag" ), t.Flag( "forceSpawn" ) ) );
		}

		foreach ( var d in root.Ptrs( "dialogsetInstances" ) )
		{
			if ( !Check( scene, f, d, "CStorySceneDialogsetInstance" ) ) continue;
			var t = trees[d];
			var slots = new List<SceneDialogsetSlot>();
			foreach ( var sl in t.Ptrs( "slots" ) )
			{
				if ( !Check( scene, f, sl, "CStorySceneDialogsetSlot" ) ) continue;
				var st = trees[sl];
				slots.Add( new SceneDialogsetSlot( st.Str( "actorName" ), st.Str( "slotName" ), (uint)st.Int( "slotNumber" ), st.Str( "actorEmotionalState" ), st.Str( "actorMimicsEmotionalState" ), st.Str( "actorPoseName" ) ) );
			}
			scene.Dialogsets.Add( new SceneDialogset( d, t.Str( "name" ), t.Str( "path" ), t.Texts( "placementTag" ), slots ) );
		}

		var sectionByChunk = new Dictionary<int, SceneSection>();
		for ( var i = 0; i < n; i++ )
		{
			var tn = f.Chunks[i].TypeName;
			var t = trees[i];
			if ( SectionTypes.Contains( tn ) )
			{
				var s = new SceneSection
				{
					ChunkIndex = i,
					TypeName = tn,
					SectionId = (uint)t.Int( "sectionId" ),
					Name = t.Str( "sectionName" ),
					IsGameplay = t.Flag( "isGameplay" ),
					CanBeSkipped = t.Flag( "canBeSkipped" ),
					IsImportant = t.Flag( "isImportant" ),
					DialogsetChangeTo = t.Str( "dialogsetChangeTo" ),
					StreamingAreaTag = t.Str( "streamingAreaTag" ),
					CutscenePath = f.Import( t, "cutscene" ),
					VideoFile = t.Str( "videoFileName" ),
					Next = t.Ptr( "nextLinkElement" ),
					Properties = t,
				};
				s.Linked.AddRange( t.Ptrs( "linkedElements" ) );
				ReadSectionBody( scene, f, trees, i, s );
				ReadEvents( scene, f, i, ends[i], s );
				scene.Sections.Add( s );
				sectionByChunk[i] = s;
			}
			else if ( NodeTypes.Contains( tn ) )
			{
				var node = new SceneNode
				{
					ChunkIndex = i,
					TypeName = tn,
					Name = t.Str( "inputName" ) is { Length: > 0 } iname ? iname : t.Str( "name" ) is { Length: > 0 } oname ? oname : t.Str( "comment" ),
					FunctionName = tn == "CStorySceneScript" ? t.Str( "functionName" ) : null,
					Condition = tn == "CStorySceneFlowCondition" ? t.Ptr( "questCondition" ) : -1,
					Properties = t,
				};
				node.Linked.AddRange( t.Ptrs( "linkedElements" ) );
				if ( tn == "CStorySceneScript" )
				{
					var bag = ScriptVariant.DecodeBag( f, ends[i], f.Chunks[i].DataOffset + f.Chunks[i].DataSize );
					if ( bag is null ) scene.Problems.Add( $"script {i}: trailer is not a parameter bag" );
					else node.Parameters.AddRange( bag );
				}
				else if ( ends[i] != f.Chunks[i].DataOffset + f.Chunks[i].DataSize )
					scene.Problems.Add( $"{tn} {i}: unread bytes" );

				if ( tn == "CStorySceneInput" )
				{
					foreach ( var m in t.Get<Cr2wArray>( "voicetagMappings" )?.Items.OfType<Cr2wStruct>() ?? [] )
						if ( m.Str( "voicetag" ) is { Length: > 0 } vt )
							scene.VoicetagMappings.Add( new SceneVoicetagMapping( vt, m.Flag( "actorOptional" ), m.Flag( "mustUseContextActor" ) ) );
				}

				scene.Nodes.Add( node );
			}
		}

		// Edges from every forward link property.
		var linkable = new HashSet<int>( scene.Sections.Select( s => s.ChunkIndex ).Concat( scene.Nodes.Select( x => x.ChunkIndex ) ) );
		void Edge( int from, int to, string label )
		{
			if ( to < 0 ) return;
			if ( !linkable.Contains( to ) ) { scene.Problems.Add( $"edge {from} -> {to}: target is {( to < n ? f.Chunks[to].TypeName : "out of range" )}" ); return; }
			scene.Edges.Add( new SceneEdge( from, to, label ) );
		}

		foreach ( var s in scene.Sections )
		{
			Edge( s.ChunkIndex, s.Next, "next" );
			if ( s.Choice is { } c )
				foreach ( var l in c.Lines ) Edge( s.ChunkIndex, l.Next, "choice" );
		}

		foreach ( var node in scene.Nodes )
		{
			var t = node.Properties;
			Edge( node.ChunkIndex, t.Ptr( "nextLinkElement" ), "next" );
			var k = 0;
			foreach ( var o in t.Ptrs( "outputs" ) ) Edge( node.ChunkIndex, o, "output " + k++ );
			if ( node.TypeName == "CStorySceneFlowCondition" ) { Edge( node.ChunkIndex, t.Ptr( "trueLink" ), "true" ); Edge( node.ChunkIndex, t.Ptr( "falseLink" ), "false" ); }
			if ( node.TypeName == "CStorySceneFlowSwitch" )
			{
				Edge( node.ChunkIndex, t.Ptr( "defaultLink" ), "default" );
				foreach ( var cs in t.Ptrs( "cases" ) )
					if ( Check( scene, f, cs, "CStorySceneFlowSwitchCase" ) ) Edge( node.ChunkIndex, trees[cs].Ptr( "thenLink" ), "case" );
			}
			foreach ( var l in t.Ptrs( "links" ) ) Edge( node.ChunkIndex, l, "link" );
		}

		// Helper chunks (conditions, choice actions) reachable from the flow.
		var pending = new Stack<int>();
		foreach ( var node in scene.Nodes ) if ( node.Condition >= 0 ) pending.Push( node.Condition );
		foreach ( var cs in Enumerable.Range( 0, n ).Where( i => f.Chunks[i].TypeName == "CStorySceneFlowSwitchCase" ) ) pending.Push( trees[cs].Ptr( "whenCondition" ) );
		foreach ( var s in scene.Sections )
			if ( s.Choice is { } c )
				foreach ( var l in c.Lines )
				{
					if ( l.Condition >= 0 ) pending.Push( l.Condition );
					var act = l.Properties.Ptr( "action" );
					if ( act >= 0 ) pending.Push( act );
				}

		while ( pending.Count > 0 )
		{
			var c = pending.Pop();
			if ( c < 0 ) continue;
			if ( c >= n ) { scene.Problems.Add( $"helper {c} out of range" ); continue; }
			if ( scene.Objects.ContainsKey( c ) ) continue;
			var o = new QuestObject { ChunkIndex = c, TypeName = f.Chunks[c].TypeName, Properties = trees[c] };
			foreach ( var field in trees[c].Fields )
			{
				if ( field.TypeName == "array:2,0,ptr:IQuestCondition" && field.Value is Cr2wArray arr )
					foreach ( var it in arr.Items )
						if ( it is Cr2wScalar { Integer: > 0 } p ) { o.Refs.Add( (int)p.Integer - 1 ); pending.Push( (int)p.Integer - 1 ); }
				if ( field.TypeName.StartsWith( "ptr:", StringComparison.Ordinal ) && field.Value is Cr2wScalar { Integer: > 0 } q ) { o.Refs.Add( (int)q.Integer - 1 ); pending.Push( (int)q.Integer - 1 ); }
				if ( field.TypeName.StartsWith( "handle:", StringComparison.Ordinal ) && f.Import( trees[c], field.Name ) is { } path ) o.Resources.Add( path );
				if ( field.TypeName.StartsWith( "soft:", StringComparison.Ordinal ) && field.Value is Cr2wScalar { Text: not null } soft ) o.Resources.Add( soft.Text );
			}
			scene.Objects[c] = o;
		}

		return scene;
	}

	static bool Check( W2Scene scene, Cr2wFile f, int chunk, string expected )
	{
		if ( chunk < 0 || chunk >= f.Chunks.Count ) { scene.Problems.Add( $"pointer {chunk} out of range" ); return false; }
		if ( f.Chunks[chunk].TypeName != expected ) { scene.Problems.Add( $"pointer {chunk} is {f.Chunks[chunk].TypeName}, expected {expected}" ); return false; }
		return true;
	}

	static void ReadSectionBody( W2Scene scene, Cr2wFile f, Cr2wStruct[] trees, int chunk, SceneSection s )
	{
		var t = trees[chunk];
		foreach ( var e in t.Ptrs( "sceneElements" ) )
		{
			if ( e < 0 || e >= trees.Length || !ElementTypes.Contains( f.Chunks[e].TypeName ) ) { scene.Problems.Add( $"section {chunk}: element {e} is not a scene element" ); continue; }
			var et = trees[e];
			var tn = f.Chunks[e].TypeName;
			s.Elements.Add( new SceneElement
			{
				ChunkIndex = e,
				TypeName = tn,
				ElementId = et.Str( "elementID" ),
				StringId = (uint)( tn == "CStorySceneLine" ? et.Int( "dialogLine" ) : et.Int( "commentText" ) ),
				VoiceTag = et.Str( "voicetag" ),
				SpeakingTo = et.Str( "speakingTo" ),
				Duration = et.Has( "approvedDuration" ) ? et.Real( "approvedDuration" ) : et.Real( "duration" ),
				IsSilent = et.Flag( "isSilent" ),
				SoundEvent = et.Str( "soundEventName" ),
				Properties = et,
			} );
		}

		var ch = t.Ptr( "choice" );
		if ( ch >= 0 && Check( scene, f, ch, "CStorySceneChoice" ) )
		{
			var ct = trees[ch];
			var choice = new SceneChoice { ChunkIndex = ch, ElementId = ct.Str( "elementID" ), TimeLimit = ct.Real( "timeLimit" ), QuestChoice = ct.Flag( "questChoice" ), Looped = ct.Flag( "isLooped" ), Properties = ct };
			foreach ( var l in ct.Ptrs( "choiceLines" ) )
			{
				if ( !Check( scene, f, l, "CStorySceneChoiceLine" ) ) continue;
				var lt = trees[l];
				var action = lt.Ptr( "action" );
				var line = new SceneChoiceLine
				{
					ChunkIndex = l,
					StringId = (uint)lt.Int( "choiceLine" ),
					Next = lt.Ptr( "nextLinkElement" ),
					Condition = lt.Ptr( "questCondition" ),
					Action = action >= 0 ? f.Chunks[action].TypeName : "",
					SingleUse = lt.Flag( "singleUseChoice" ),
					Emphasis = lt.Flag( "emphasisLine" ),
					Properties = lt,
				};
				foreach ( var m in lt.Ptrs( "memo" ) )
					if ( m < trees.Length && f.Chunks[m].TypeName == "CFactsDBChoiceMemo" ) line.Memos.Add( new SceneChoiceMemo( trees[m].Str( "factID" ), trees[m].Int( "value" ) ) );
					else scene.Problems.Add( $"choice line {l}: memo {m} is not a CFactsDBChoiceMemo" );
				choice.Lines.Add( line );
			}
			s.Choice = choice;
		}

		foreach ( var v in t.Ptrs( "variants" ) )
		{
			if ( !Check( scene, f, v, "CStorySceneSectionVariant" ) ) continue;
			var vt = trees[v];
			var variant = new SceneVariant { ChunkIndex = v, Id = (uint)vt.Int( "id" ), LocaleId = (uint)vt.Int( "localeId" ) };
			foreach ( var info in vt.Get<Cr2wArray>( "elementInfo" )?.Items.OfType<Cr2wStruct>() ?? [] )
				variant.Elements.Add( (info.Str( "elementId" ), info.Real( "approvedDuration" )) );
			variant.Events.AddRange( vt.Texts( "events" ) );
			s.Variants.Add( variant );
		}

		foreach ( var ei in t.Ptrs( "eventsInfo" ) )
			if ( Check( scene, f, ei, "CStorySceneEventInfo" ) )
				s.EventInfos.Add( (trees[ei].Guid( "eventGuid" ), (uint)trees[ei].Int( "sectionVariantId" )) );
	}

	/// <summary>
	/// The event list in the trailing bytes of a section chunk: u32 count, then per event u32 size (counts itself), u16 class name index, a property list
	/// (leading byte, properties, u16 0). Verified: it consumes the trailer of every section exactly (62,000+ sections, see the sweep).
	/// </summary>
	static void ReadEvents( W2Scene scene, Cr2wFile f, int chunk, int end, SceneSection s )
	{
		var limit = f.Chunks[chunk].DataOffset + f.Chunks[chunk].DataSize;
		var d = f.Data;
		if ( end + 4 > limit ) { scene.Problems.Add( $"section {chunk}: no event count" ); return; }
		var count = (int)BinaryPrimitives.ReadUInt32LittleEndian( d.AsSpan( end ) );
		var at = end + 4;
		for ( var i = 0; i < count; i++ )
		{
			if ( at + 6 > limit ) { scene.Problems.Add( $"section {chunk}: event {i} header past the chunk" ); return; }
			var size = (int)BinaryPrimitives.ReadUInt32LittleEndian( d.AsSpan( at ) );
			var cls = BinaryPrimitives.ReadUInt16LittleEndian( d.AsSpan( at + 4 ) );
			if ( size < 6 || at + size > limit || cls >= f.Names.Count ) { scene.Problems.Add( $"section {chunk}: event {i} has a bad size or class" ); return; }
			var name = f.Names[cls];
			var body = Cr2wReader.ReadValueAt( f, name, at + 6, at + size );
			if ( body is Cr2wStruct props )
			{
				var guid = props.Get( "GUID" ) as Cr2wScalar ?? props.Get( "eventGuid" ) as Cr2wScalar;
				s.Events.Add( new SceneEvent( name, guid?.Text ?? "", props ) );
			}
			else
			{
				scene.Problems.Add( $"section {chunk}: event {i} ({name}) did not read as a property list" );
				s.Events.Add( new SceneEvent( name, "", new Cr2wStruct( [] ) ) );
			}
			at += size;
		}

		if ( at != limit ) scene.Problems.Add( $"section {chunk}: {limit - at} bytes after the events" );
	}
}
