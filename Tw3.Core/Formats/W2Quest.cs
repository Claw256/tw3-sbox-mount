using System.Buffers.Binary;
using System.Text;
using Tw3.CR2W;

namespace Tw3.Formats;

/// <summary>Small typed accessors over a decoded property list; absent properties give the default. Pointers and positive handles are returned as chunk indices (the stored value minus one), -1 for none.</summary>
internal static class CrGet
{
	public static string Str( this Cr2wStruct s, string name ) => (s.Get( name ) as Cr2wScalar)?.Text ?? "";

	public static long Int( this Cr2wStruct s, string name, long fallback = 0 ) => s.Get( name ) is Cr2wScalar c ? c.Integer : fallback;

	public static float Real( this Cr2wStruct s, string name, float fallback = 0 ) => s.Get( name ) is Cr2wScalar c ? (float)c.Real : fallback;

	public static bool Flag( this Cr2wStruct s, string name, bool fallback = false ) => s.Get( name ) is Cr2wScalar c ? c.Integer != 0 : fallback;

	public static bool Has( this Cr2wStruct s, string name ) => s.Get( name ) is not null;

	/// <summary>A pointer or handle to a chunk of the same file: stored value N > 0 is chunk N - 1; a negative handle is an import (see <see cref="Import"/>).</summary>
	public static int Ptr( this Cr2wStruct s, string name ) => s.Get( name ) is Cr2wScalar c && c.Integer > 0 ? (int)c.Integer - 1 : -1;

	public static List<int> Ptrs( this Cr2wStruct s, string name )
	{
		var list = new List<int>();
		if ( s.Get( name ) is Cr2wArray a )
			foreach ( var it in a.Items )
				if ( it is Cr2wScalar c && c.Integer > 0 )
					list.Add( (int)c.Integer - 1 );
		return list;
	}

	/// <summary>Text of every scalar in an array (TagList, array of CName, array of String, enum arrays); a lone enum flag list too.</summary>
	public static List<string> Texts( this Cr2wStruct s, string name )
	{
		var list = new List<string>();
		switch ( s.Get( name ) )
		{
			case Cr2wArray a:
				foreach ( var it in a.Items )
					if ( it is Cr2wScalar c && c.Text is not null )
						list.Add( c.Text );
				break;
			case Cr2wScalar { Text: not null } one:
				list.Add( one.Text );
				break;
		}
		return list;
	}

	/// <summary>A handle property that points into the imports table (negative value): the depot path, else null.</summary>
	public static string? Import( this Cr2wFile f, Cr2wStruct s, string name )
	{
		if ( s.Get( name ) is Cr2wScalar c && c.Integer < 0 && -c.Integer <= f.Imports.Count )
			return f.Imports[(int)(-c.Integer) - 1].Path;
		return null;
	}

	/// <summary>A soft handle (the reader already resolved it to the import path), null when empty.</summary>
	public static string? Soft( this Cr2wStruct s, string name ) => (s.Get( name ) as Cr2wScalar)?.Text;

	/// <summary>A GameTime struct (m_seconds) in seconds.</summary>
	public static int GameSeconds( this Cr2wStruct s, string name ) => s.Get<Cr2wStruct>( name )?.Int( "m_seconds" ) is long v ? (int)v : 0;

	public static string Guid( this Cr2wStruct s, string name = "guid" ) => (s.Get( name ) as Cr2wScalar)?.Text ?? "";
}

/// <summary>
/// A typed script value (CVariant): <see cref="TypeName"/> is the engine type; <see cref="Value"/> holds a long (integers, Bool), double (Float, Double), string (CName, String, CGUID),
/// a string list (TagList) or, for structs and arrays, the generic <see cref="Cr2wValue"/> tree (only when the value was read from the file's trailing bag, which has file offsets).
/// A value this decoder cannot read keeps its payload in <see cref="Raw"/>.
/// </summary>
public sealed record ScriptValue( string TypeName, object? Value, byte[]? Raw )
{
	/// <summary>One-line text of a generic value: scalars as their text or number, structs as {name=value ...}, arrays as [a, b, ...].</summary>
	public static string Summarize( Cr2wValue v ) => v switch
	{
		Cr2wScalar s => s.Text ?? ( s.Real != 0 && s.Integer == 0 ? s.Real.ToString( "G9", System.Globalization.CultureInfo.InvariantCulture ) : s.Integer.ToString( System.Globalization.CultureInfo.InvariantCulture ) ),
		Cr2wStruct st => "{" + string.Join( " ", st.Fields.Select( f => f.Name + "=" + Summarize( f.Value ) ) ) + "}",
		Cr2wArray a => "[" + string.Join( ", ", a.Items.Take( 8 ).Select( Summarize ) ) + ( a.Items.Count > 8 ? $", ... {a.Items.Count}" : "" ) + "]",
		Cr2wBlob b => $"blob[{b.Bytes.Length}]",
		Cr2wRaw r => $"raw[{r.Bytes.Length}]",
		_ => v.ToString() ?? "",
	};

	public override string ToString() => Value switch
	{
		null => $"{TypeName}[raw {Raw?.Length}]",
		IEnumerable<string> list => string.Join( ",", list ),
		Cr2wValue v => Summarize( v ),
		_ => Convert.ToString( Value, System.Globalization.CultureInfo.InvariantCulture ) ?? "",
	};
}

/// <summary>A named argument of a scripted quest block or scene script step.</summary>
public sealed record ScriptParam( string Name, ScriptValue Value );

/// <summary>
/// CVariant: u16 type name index, u32 size (counts itself, so the payload is size - 4 bytes), payload. Layout verified on every quest script parameter
/// (2,809 in .w2quest) and every trailer entry; the payload encodings are the normal property encodings.
/// </summary>
public static class ScriptVariant
{
	/// <summary>Decodes a variant from the property bytes (type index, size, payload). Null when the bytes do not fit the layout.</summary>
	public static ScriptValue? Decode( Cr2wFile f, ReadOnlySpan<byte> bytes )
	{
		if ( bytes.Length < 6 ) return null;
		var typeIdx = BinaryPrimitives.ReadUInt16LittleEndian( bytes );
		var size = (int)BinaryPrimitives.ReadUInt32LittleEndian( bytes[2..] );
		if ( typeIdx >= f.Names.Count || size != bytes.Length - 2 ) return null;
		return DecodePayload( f, f.Names[typeIdx], bytes[6..] );
	}

	public static ScriptValue DecodePayload( Cr2wFile f, string type, ReadOnlySpan<byte> p )
	{
		try
		{
			switch ( type )
			{
				case "Bool" or "Uint8" when p.Length == 1: return new( type, (long)p[0], null );
				case "Int8" when p.Length == 1: return new( type, (long)(sbyte)p[0], null );
				case "Int16" when p.Length == 2: return new( type, (long)BinaryPrimitives.ReadInt16LittleEndian( p ), null );
				case "Uint16" when p.Length == 2: return new( type, (long)BinaryPrimitives.ReadUInt16LittleEndian( p ), null );
				case "Int32" when p.Length == 4: return new( type, (long)BinaryPrimitives.ReadInt32LittleEndian( p ), null );
				case "Uint32" when p.Length == 4: return new( type, (long)BinaryPrimitives.ReadUInt32LittleEndian( p ), null );
				case "Int64" when p.Length == 8: return new( type, BinaryPrimitives.ReadInt64LittleEndian( p ), null );
				case "Uint64" when p.Length == 8: return new( type, (long)BinaryPrimitives.ReadUInt64LittleEndian( p ), null );
				case "Float" when p.Length == 4: return new( type, (double)BinaryPrimitives.ReadSingleLittleEndian( p ), null );
				case "Double" when p.Length == 8: return new( type, BinaryPrimitives.ReadDoubleLittleEndian( p ), null );
				case "CName" when p.Length == 2:
				{
					var i = BinaryPrimitives.ReadUInt16LittleEndian( p );
					return new( type, i < f.Names.Count ? f.Names[i] : "", null );
				}
				case "CGUID" when p.Length == 16: return new( type, new Guid( p ).ToString(), null );
				case "String":
				{
					var b = p[0];
					var at = 1;
					var len = b & 0x3F;
					if ( (b & 0x40) != 0 ) len |= (p[at++] & 0x7F) << 6;
					var bytes = (b & 0x80) != 0 ? len : len * 2;
					if ( at + bytes != p.Length ) break;
					return new( type, (b & 0x80) != 0 ? Encoding.Latin1.GetString( p.Slice( at, bytes ) ) : Encoding.Unicode.GetString( p.Slice( at, bytes ) ), null );
				}
				case "TagList" when p.Length >= 1 && p.Length == 1 + p[0] * 2:
				{
					var tags = new List<string>();
					for ( var i = 0; i < p[0]; i++ )
					{
						var n = BinaryPrimitives.ReadUInt16LittleEndian( p[(1 + i * 2)..] );
						tags.Add( n < f.Names.Count ? f.Names[n] : "" );
					}
					return new( type, tags, null );
				}
			}

			// Enum values are one name index.
			if ( type.Length > 2 && type[0] == 'E' && char.IsUpper( type[1] ) && p.Length == 2 )
			{
				var i = BinaryPrimitives.ReadUInt16LittleEndian( p );
				if ( i < f.Names.Count ) return new( type, f.Names[i], null );
			}
		}
		catch ( IndexOutOfRangeException )
		{
		}
		catch ( ArgumentOutOfRangeException )
		{
		}

		return new( type, null, p.ToArray() );
	}

	/// <summary>
	/// Decodes a trailing parameter bag: entries of u16 name index, a variant (u16 type, u32 size, payload), ended by a u16 0. Returns null when the bytes do not tile exactly.
	/// Found after the property list of CQuestScriptBlock and CStorySceneScript chunks (it repeats the parameters).
	/// </summary>
	public static List<ScriptParam>? DecodeBag( Cr2wFile f, int start, int end )
	{
		var d = f.Data;
		var at = start;
		var list = new List<ScriptParam>();
		while ( true )
		{
			if ( at + 2 > end ) return null;
			var name = BinaryPrimitives.ReadUInt16LittleEndian( d.AsSpan( at ) );
			at += 2;
			if ( name == 0 ) return at == end ? list : null;
			if ( at + 6 > end || name >= f.Names.Count ) return null;
			var typeIdx = BinaryPrimitives.ReadUInt16LittleEndian( d.AsSpan( at ) );
			var size = (int)BinaryPrimitives.ReadUInt32LittleEndian( d.AsSpan( at + 2 ) );
			if ( size < 4 || at + 2 + size > end || typeIdx >= f.Names.Count ) return null;
			var tn = f.Names[typeIdx];
			var value = DecodePayload( f, tn, d.AsSpan( at + 6, size - 4 ) );
			if ( value.Value is null && Cr2wReader.ReadValueAt( f, tn, at + 6, at + 2 + size ) is { } generic and not Cr2wRaw )
				value = new ScriptValue( tn, generic, null );
			list.Add( new ScriptParam( f.Names[name], value ) );
			at += 2 + size;
		}
	}
}

/// <summary>An output socket connection of a block: output socket <see cref="Socket"/> leads to the input socket <see cref="InputName"/> of block chunk <see cref="TargetBlock"/>.</summary>
public sealed record QuestConnection( string Socket, int TargetBlock, string InputName );

/// <summary>
/// One node of a quest graph (a chunk whose class is a CQuestGraphBlock subclass). <see cref="Graph"/> is the chunk index of the graph that lists it.
/// <see cref="Objects"/> are the non-block chunks it points at (conditions, spawnset actions, AI trees, journal paths); <see cref="Properties"/> keeps every raw property.
/// </summary>
public sealed class QuestBlock
{
	public int ChunkIndex { get; init; }
	public string TypeName { get; init; } = "";
	public string Guid { get; init; } = "";
	public int Graph { get; init; } = -1;
	/// <summary>The user-visible name (name property), else the comment, else the caption; empty when none.</summary>
	public string Label { get; init; } = "";
	public string Comment { get; init; } = "";
	public List<QuestConnection> Connections { get; } = [];
	public Cr2wStruct Properties { get; init; } = new( [] );
	/// <summary>Chunk index of the embedded graph of a phase block (a quest "sub-phase" drawn inline), -1 when none.</summary>
	public int EmbeddedGraph { get; init; } = -1;
	/// <summary>Depot path of the referenced .w2phase (phase blocks), or an embedded-chunk handle when null and <see cref="PhaseHandle"/> is positive.</summary>
	public string? PhasePath { get; init; }
	public long PhaseHandle { get; init; }
	/// <summary>The scene of a scene or dialog block (.w2scene depot path), null for others.</summary>
	public string? ScenePath { get; init; }
	/// <summary>Script blocks: the script function called (a native or .ws function taking the parameters).</summary>
	public string? FunctionName { get; init; }
	public List<ScriptParam> Parameters { get; } = [];
	public List<int> Objects { get; } = [];
}

/// <summary>A quest graph: <see cref="Blocks"/> are chunk indices. <see cref="OwnerBlock"/> is the phase block that embeds it (-1 for the root graph).</summary>
public sealed class QuestGraph
{
	public int ChunkIndex { get; init; }
	public int OwnerBlock { get; init; } = -1;
	public List<int> Blocks { get; } = [];
	public bool SourceDataRemoved { get; init; }
}

/// <summary>A chunk that is not a graph or a block but is reachable from one: a condition, a spawnset action, an AI action tree, a journal path.</summary>
public sealed class QuestObject
{
	public int ChunkIndex { get; init; }
	public string TypeName { get; init; } = "";
	public Cr2wStruct Properties { get; init; } = new( [] );
	/// <summary>Chunks this object points at (ptr/handle properties, nested arrays included).</summary>
	public List<int> Refs { get; } = [];
	/// <summary>Resource paths of its soft handles and import handles.</summary>
	public List<string> Resources { get; } = [];
}

/// <summary>A reference to a fact of the facts database: where it is read or written and with which operator and value.</summary>
public sealed record QuestFactUse( string FactId, string Kind, string Compare, long Value, int Chunk );

/// <summary>
/// A decoded .w2quest or .w2phase (both are CR2W files whose chunk 0 is a CQuest or CQuestPhase pointing at a CQuestGraph). Verified over all 168 + 873 files: 0 parse failures,
/// connection targets always blocks of the same graph, see docs\QUESTS.md. The graph is the shipped (cooked) form: <c>sourceDataRemoved</c> is set and only the
/// <c>cachedConnections</c> of each block carry the edges.
/// </summary>
public sealed class W2Quest
{
	public string Kind { get; private init; } = "";
	public int RootGraph { get; private init; } = -1;
	public List<QuestGraph> Graphs { get; } = [];
	public Dictionary<int, QuestBlock> Blocks { get; } = [];
	public Dictionary<int, QuestObject> Objects { get; } = [];
	public IReadOnlyList<Cr2wImport> Imports { get; private init; } = [];
	public List<QuestFactUse> Facts { get; } = [];
	/// <summary>Oddities that were resolved (a block listed by two graphs).</summary>
	public List<string> Notes { get; } = [];
	/// <summary>Problems found while resolving references (empty for every shipped file).</summary>
	public List<string> Problems { get; } = [];

	/// <summary>Distinct .w2phase paths referenced by phase blocks.</summary>
	public IEnumerable<string> PhasePaths => Blocks.Values.Select( b => b.PhasePath ).Where( p => p is not null ).Distinct()!;

	/// <summary>Distinct .w2scene paths referenced by scene and dialog blocks.</summary>
	public IEnumerable<string> ScenePaths => Blocks.Values.Select( b => b.ScenePath ).Where( p => p is not null ).Distinct()!;

	public QuestGraph? Root => Graphs.FirstOrDefault( g => g.ChunkIndex == RootGraph );

	public static readonly string[] OperatorNames = ["CF_Equal", "CF_NotEqual", "CF_Less", "CF_LessEqual", "CF_Greater", "CF_GreaterEqual"];

	public static W2Quest Parse( byte[] data ) => Parse( Cr2wFile.Parse( data ) );

	public static W2Quest Parse( Cr2wFile f )
	{
		if ( f.Chunks.Count == 0 || f.Chunks[0].TypeName is not ("CQuest" or "CQuestPhase") )
			throw new InvalidDataException( "chunk 0 is not a CQuest or CQuestPhase" );

		var trees = new Cr2wStruct[f.Chunks.Count];
		for ( var i = 0; i < trees.Length; i++ )
		{
			trees[i] = Cr2wReader.ReadChunk( f, f.Chunks[i], out var end );
			var tail = f.Chunks[i].DataOffset + f.Chunks[i].DataSize - end;
			// Only script blocks carry a trailing parameter bag; anything else left over is a layout surprise.
			if ( tail != 0 && f.Chunks[i].TypeName != "CQuestScriptBlock" )
				throw new InvalidDataException( $"chunk {i} {f.Chunks[i].TypeName}: {tail} unread bytes" );
		}

		var q = new W2Quest { Kind = f.Chunks[0].TypeName, RootGraph = trees[0].Ptr( "graph" ), Imports = f.Imports };

		// Graphs first: they say which chunks are blocks.
		var blockGraph = new Dictionary<int, int>();
		for ( var i = 0; i < trees.Length; i++ )
		{
			if ( f.Chunks[i].TypeName != "CQuestGraph" ) continue;
			foreach ( var b in trees[i].Ptrs( "graphBlocks" ) )
			{
				if ( b >= trees.Length ) { q.Problems.Add( $"graph {i}: block {b} out of range" ); continue; }
				if ( blockGraph.TryAdd( b, i ) ) continue;
				// Two files list one block in two graphs; the block's own parent field says which graph it belongs to.
				q.Notes.Add( $"block {b} listed by graphs {blockGraph[b]} and {i}" );
				if ( f.Chunks[b].ParentId == (uint)i + 1 ) blockGraph[b] = i;
			}
		}

		// Phase blocks that embed a graph own it.
		var owner = new Dictionary<int, int>();
		foreach ( var (b, _) in blockGraph )
		{
			var e = trees[b].Ptr( "embeddedGraph" );
			if ( e >= 0 ) owner[e] = b;
		}

		foreach ( var i in Enumerable.Range( 0, trees.Length ).Where( i => f.Chunks[i].TypeName == "CQuestGraph" ) )
		{
			var g = new QuestGraph { ChunkIndex = i, OwnerBlock = owner.GetValueOrDefault( i, -1 ), SourceDataRemoved = trees[i].Flag( "sourceDataRemoved" ) };
			g.Blocks.AddRange( trees[i].Ptrs( "graphBlocks" ).Where( b => b < trees.Length && blockGraph.GetValueOrDefault( b, -1 ) == g.ChunkIndex ) );
			q.Graphs.Add( g );
		}

		foreach ( var (b, g) in blockGraph )
		{
			var t = trees[b];
			var tn = f.Chunks[b].TypeName;
			if ( f.Chunks[b].ParentId != (uint)g + 1 ) q.Problems.Add( $"block {b} parent {f.Chunks[b].ParentId} is not its graph {g}" );

			var phaseHandle = t.Int( "phase" );
			var block = new QuestBlock
			{
				ChunkIndex = b,
				TypeName = tn,
				Guid = t.Guid(),
				Graph = g,
				Comment = t.Str( "comment" ),
				Label = FirstNonEmpty( t.Str( "name" ), t.Str( "comment" ), t.Str( "caption" ) ),
				Properties = t,
				EmbeddedGraph = t.Ptr( "embeddedGraph" ),
				PhaseHandle = phaseHandle,
				PhasePath = f.Import( t, "phase" ),
				ScenePath = t.Soft( "scene" ) ?? t.Soft( "targetScene" ),
				FunctionName = tn == "CQuestScriptBlock" ? t.Str( "functionName" ) : null,
			};
			if ( tn == "CQuestPhaseBlock" && t.Has( "phase" ) && phaseHandle >= 0 && block.PhasePath is null )
				q.Problems.Add( $"phase block {b}: handle {phaseHandle} is not an import" );

			if ( t.Get<Cr2wArray>( "cachedConnections" ) is { } cc )
				foreach ( var sock in cc.Items.OfType<Cr2wStruct>() )
				{
					var socket = sock.Str( "socketId" );
					if ( sock.Get<Cr2wArray>( "blocks" ) is not { } blocks ) continue;
					foreach ( var d in blocks.Items.OfType<Cr2wStruct>() )
					{
						// The names of this struct's two fields come out of the name table as "ock" and "putName" (verified on every file); accept the full spellings too.
						var target = d.Get( "block" ) ?? d.Get( "ock" );
						var input = (d.Get( "inputName" ) ?? d.Get( "putName" )) as Cr2wScalar;
						var tp = target is Cr2wScalar { Integer: > 0 } c ? (int)c.Integer - 1 : -1;
						if ( tp < 0 || !blockGraph.TryGetValue( tp, out var tg ) ) { q.Problems.Add( $"block {b}: connection target {tp} is not a block" ); continue; }
						if ( tg != g ) q.Problems.Add( $"block {b}: connection leaves its graph" );
						block.Connections.Add( new QuestConnection( socket, tp, input?.Text ?? "" ) );
					}
				}

			if ( tn == "CQuestScriptBlock" )
				ReadScript( f, b, t, block, q );

			q.Blocks[b] = block;
		}

		if ( q.Blocks.Count == 0 ) q.Problems.Add( "no blocks" );

		// Objects reachable from blocks (pointer closure over non-block chunks).
		var pending = new Stack<(int Chunk, QuestBlock? Block)>();
		foreach ( var blk in q.Blocks.Values )
			foreach ( var r in References( blk.Properties, skip: ["cachedConnections", "embeddedGraph"] ) )
				pending.Push( (r, blk) );
		while ( pending.Count > 0 )
		{
			var (c, blk) = pending.Pop();
			if ( c < 0 || c >= trees.Length ) { q.Problems.Add( $"reference {c} out of range" ); continue; }
			if ( blockGraph.ContainsKey( c ) || f.Chunks[c].TypeName == "CQuestGraph" ) continue;
			if ( blk is not null && !blk.Objects.Contains( c ) ) blk.Objects.Add( c );
			if ( q.Objects.ContainsKey( c ) ) continue;
			var o = new QuestObject { ChunkIndex = c, TypeName = f.Chunks[c].TypeName, Properties = trees[c] };
			foreach ( var r in References( trees[c], [] ) ) { o.Refs.Add( r ); pending.Push( (r, null) ); }
			CollectResources( f, trees[c], o.Resources );
			q.Objects[c] = o;
		}

		foreach ( var blk in q.Blocks.Values )
		{
			if ( blk.TypeName == "CQuestFactsDBChangingBlock" )
				q.Facts.Add( new QuestFactUse( blk.Properties.Str( "factID" ), "set", blk.Properties.Flag( "setExactValue" ) ? "exact" : "add", blk.Properties.Int( "value" ), blk.ChunkIndex ) );
		}

		foreach ( var o in q.Objects.Values )
		{
			var p = o.Properties;
			switch ( o.TypeName )
			{
				case "CQuestFactsDBCondition" or "CQuestFactsDBForbiddenCondition":
					q.Facts.Add( new QuestFactUse( p.Str( "factId" ), o.TypeName == "CQuestFactsDBCondition" ? "test" : "forbidden", p.Str( "compareFunc" ), p.Int( "value" ), o.ChunkIndex ) );
					break;
				case "CQuestFactsDBExCondition":
					q.Facts.Add( new QuestFactUse( p.Str( "factId1" ) + "|" + p.Str( "factId2" ), "compare", p.Str( "compareFunc" ), 0, o.ChunkIndex ) );
					break;
			}
		}

		return q;
	}

	/// <summary>
	/// Follows a CJournalPath chunk (the entry/questEntry/objectiveEntry/mappinEntry properties of journal blocks and journal-status conditions) through its child links:
	/// the first step carries the .journal resource, every step the guid of an entry of that file (quest, phase, objective, ...); the last step is the target.
	/// </summary>
	public List<JournalPathStep> JournalPath( int chunk )
	{
		var steps = new List<JournalPathStep>();
		for ( var guard = 0; chunk >= 0 && guard < 64; guard++ )
		{
			if ( !Objects.TryGetValue( chunk, out var o ) || o.TypeName != "CJournalPath" ) break;
			steps.Add( new JournalPathStep( o.Properties.Guid(), o.Properties.Soft( "resource" ) ) );
			chunk = o.Properties.Ptr( "child" );
		}
		return steps;
	}

	static string FirstNonEmpty( params string[] values ) => values.FirstOrDefault( v => v.Length > 0 ) ?? "";

	static void ReadScript( Cr2wFile f, int chunk, Cr2wStruct t, QuestBlock block, W2Quest q )
	{
		// The trailing bag (after the property list) repeats the "parameters" property but also carries the struct and array values, which the property copy hides in raw bytes.
		Cr2wReader.ReadChunk( f, f.Chunks[chunk], out var end );
		var bag = ScriptVariant.DecodeBag( f, end, f.Chunks[chunk].DataOffset + f.Chunks[chunk].DataSize );
		if ( bag is null ) { q.Problems.Add( $"script block {chunk}: trailer is not a parameter bag" ); return; }
		block.Parameters.AddRange( bag );

		var names = t.Get<Cr2wArray>( "parameters" )?.Items.OfType<Cr2wStruct>().Select( p => p.Str( "name" ) ).ToList() ?? [];
		if ( !names.SequenceEqual( bag.Select( p => p.Name ) ) )
			q.Problems.Add( $"script block {chunk}: trailer bag names differ from the parameters property" );
		else if ( t.Get<Cr2wArray>( "parameters" ) is { } arr )
			for ( var i = 0; i < bag.Count; i++ )
				if ( arr.Items[i] is Cr2wStruct { } p && p.Get( "value" ) is Cr2wRaw raw && ScriptVariant.Decode( f, raw.Bytes ) is { Value: not null } scalar && scalar.TypeName == bag[i].Value.TypeName && scalar.ToString() != bag[i].Value.ToString() )
					q.Problems.Add( $"script block {chunk}: parameter {bag[i].Name} differs between property and trailer" );
	}

	/// <summary>Every chunk a property list points at through ptr or handle values (positive), searching nested structs and arrays.</summary>
	static IEnumerable<int> References( Cr2wStruct s, string[] skip )
	{
		foreach ( var fld in s.Fields )
		{
			if ( skip.Contains( fld.Name ) ) continue;
			if ( fld.TypeName.StartsWith( "ptr:", StringComparison.Ordinal ) || fld.TypeName.StartsWith( "handle:", StringComparison.Ordinal ) )
			{
				if ( fld.Value is Cr2wScalar { Integer: > 0 } c ) yield return (int)c.Integer - 1;
			}
			else
				foreach ( var r in ReferencesIn( fld.TypeName, fld.Value ) ) yield return r;
		}
	}

	static IEnumerable<int> ReferencesIn( string type, Cr2wValue v )
	{
		switch ( v )
		{
			case Cr2wStruct st:
				foreach ( var r in References( st, [] ) ) yield return r;
				break;
			case Cr2wArray a when a.ElementType.StartsWith( "ptr:", StringComparison.Ordinal ) || a.ElementType.StartsWith( "handle:", StringComparison.Ordinal ):
				foreach ( var it in a.Items )
					if ( it is Cr2wScalar { Integer: > 0 } c ) yield return (int)c.Integer - 1;
				break;
			case Cr2wArray a:
				foreach ( var it in a.Items )
					foreach ( var r in ReferencesIn( a.ElementType, it ) ) yield return r;
				break;
		}
	}

	static void CollectResources( Cr2wFile f, Cr2wStruct s, List<string> into )
	{
		foreach ( var fld in s.Fields )
		{
			if ( fld.TypeName.StartsWith( "soft:", StringComparison.Ordinal ) && fld.Value is Cr2wScalar { Text: not null } soft ) into.Add( soft.Text );
			else if ( fld.TypeName.StartsWith( "handle:", StringComparison.Ordinal ) && f.Import( s, fld.Name ) is { } path ) into.Add( path );
			else if ( fld.Value is Cr2wStruct st ) CollectResources( f, st, into );
		}
	}
}
