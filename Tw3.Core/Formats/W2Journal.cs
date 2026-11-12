using Tw3.CR2W;

namespace Tw3.Formats;

/// <summary>A localized string property of a journal entry (name, title, description): the property name and the string id.</summary>
public sealed record JournalText( string Property, uint StringId );

/// <summary>
/// One node of a journal tree (CJournalQuest, CJournalQuestPhase, CJournalQuestObjective, CJournalQuestMapPin, CJournalCharacter, CJournalCreature, CJournalTutorial, ...).
/// <see cref="Guid"/> and <see cref="ParentGuid"/> tie the tree together (quest blocks refer to entries by <see cref="Guid"/> through CJournalPath chains);
/// <see cref="Properties"/> keeps the type-specific values (type, world, count, mapPinID, radius, ...).
/// </summary>
public sealed class JournalEntry
{
	public int ChunkIndex { get; init; }
	public string TypeName { get; init; } = "";
	public string BaseName { get; init; } = "";
	public string Guid { get; init; } = "";
	public string ParentGuid { get; init; } = "";
	public uint Order { get; init; }
	public int Index { get; init; } = -1;
	public string ScriptId { get; init; } = "";
	public List<JournalText> Texts { get; } = [];
	public List<JournalEntry> Children { get; } = [];
	public Cr2wStruct Properties { get; init; } = new( [] );
}

/// <summary>A link to a journal entry (CJournalPath chain): each element names a .journal resource and the guid of an entry inside it; the last element is the target.</summary>
public sealed record JournalPathStep( string Guid, string? Resource );

/// <summary>
/// A decoded .journal: CJournalResource at chunk 0 points at the root entry, entries nest through <c>children</c>. Verified over all 1,442 files (0 failures,
/// every chunk but the CJournalPath helpers is in the tree, the parentGuid of a child equals its parent's guid except in copied entries), see docs\QUESTS.md.
/// </summary>
public sealed class W2Journal
{
	public JournalEntry Root { get; private init; } = null!;
	public Dictionary<int, JournalEntry> Entries { get; } = [];
	/// <summary>The CJournalPath chains in the file (some entries link to others, e.g. a quest to its hunting monster), by first chunk.</summary>
	public Dictionary<int, List<JournalPathStep>> Paths { get; } = [];
	public List<string> Problems { get; } = [];
	/// <summary>Resolved oddities: copied entries whose children keep the original's parentGuid.</summary>
	public List<string> Notes { get; } = [];

	/// <summary>Every entry, parents before children.</summary>
	public IEnumerable<JournalEntry> All() => Flatten( Root );

	static IEnumerable<JournalEntry> Flatten( JournalEntry e )
	{
		yield return e;
		foreach ( var c in e.Children )
			foreach ( var x in Flatten( c ) )
				yield return x;
	}

	public static W2Journal Parse( byte[] data ) => Parse( Cr2wFile.Parse( data ) );

	public static W2Journal Parse( Cr2wFile f )
	{
		if ( f.Chunks.Count == 0 || f.Chunks[0].TypeName != "CJournalResource" )
			throw new InvalidDataException( "chunk 0 is not a CJournalResource" );

		var n = f.Chunks.Count;
		var trees = new Cr2wStruct[n];
		for ( var i = 0; i < n; i++ )
		{
			trees[i] = Cr2wReader.ReadChunk( f, f.Chunks[i], out var end );
			if ( end != f.Chunks[i].DataOffset + f.Chunks[i].DataSize )
				throw new InvalidDataException( $"chunk {i} {f.Chunks[i].TypeName}: unread bytes" );
		}

		var problems = new List<string>();
		var notes = new List<string>();
		var entries = new Dictionary<int, JournalEntry>();
		JournalEntry Make( int i )
		{
			var t = trees[i];
			var e = new JournalEntry
			{
				ChunkIndex = i,
				TypeName = f.Chunks[i].TypeName,
				BaseName = t.Str( "baseName" ),
				Guid = t.Guid(),
				ParentGuid = t.Guid( "parentGuid" ),
				Order = (uint)t.Int( "order" ),
				Index = t.Has( "index" ) ? (int)t.Int( "index" ) : -1,
				ScriptId = t.Str( "uniqueScriptIdentifier" ),
				Properties = t,
			};
			foreach ( var fld in t.Fields )
				if ( fld.TypeName == "LocalizedString" && fld.Value is Cr2wScalar s )
					e.Texts.Add( new JournalText( fld.Name, (uint)s.Integer ) );
			return e;
		}

		var rootChunk = trees[0].Ptr( "entry" );
		if ( rootChunk < 0 || rootChunk >= n ) throw new InvalidDataException( "journal resource has no entry" );

		var root = Make( rootChunk );
		entries[rootChunk] = root;
		var queue = new Queue<JournalEntry>();
		queue.Enqueue( root );
		while ( queue.Count > 0 )
		{
			var parent = queue.Dequeue();
			foreach ( var c in trees[parent.ChunkIndex].Ptrs( "children" ) )
			{
				if ( c >= n || !f.Chunks[c].TypeName.StartsWith( "CJournal", StringComparison.Ordinal ) ) { problems.Add( $"child {c} of {parent.ChunkIndex} is not a journal entry" ); continue; }
				if ( entries.ContainsKey( c ) ) { problems.Add( $"entry {c} has two parents" ); continue; }
				var e = Make( c );
				if ( e.ParentGuid != parent.Guid ) notes.Add( $"entry {c}: parentGuid is not the parent's guid" );
				entries[c] = e;
				parent.Children.Add( e );
				queue.Enqueue( e );
			}
		}

		var j = new W2Journal { Root = root };
		foreach ( var (k, v) in entries ) j.Entries[k] = v;
		j.Problems.AddRange( problems );
		j.Notes.AddRange( notes );

		for ( var i = 1; i < n; i++ )
		{
			if ( f.Chunks[i].TypeName == "CJournalPath" )
			{
				var steps = new List<JournalPathStep>();
				var at = i;
				var guard = 0;
				while ( at >= 0 && guard++ < 64 )
				{
					if ( at >= n || f.Chunks[at].TypeName != "CJournalPath" ) { j.Problems.Add( $"path {i}: link {at} is not a CJournalPath" ); break; }
					steps.Add( new JournalPathStep( trees[at].Guid(), trees[at].Soft( "resource" ) ) );
					at = trees[at].Ptr( "child" );
				}
				j.Paths[i] = steps;
			}
			else if ( !entries.ContainsKey( i ) )
				j.Problems.Add( $"chunk {i} {f.Chunks[i].TypeName} is not in the tree" );
		}

		return j;
	}
}
