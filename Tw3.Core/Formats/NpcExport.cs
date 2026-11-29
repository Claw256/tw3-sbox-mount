using System.Text.Json;
using Tw3.Archive;
using Tw3.CR2W;

namespace Tw3.Formats;

/// <summary>
/// The census of the characters of one world (NPCs, monsters, animals): entities placed in the layers with a character rig, and the creatures of every encounter's spawn tree at the spawn points their tags name.
/// Used by the mount (<c>mount://witcher3/data/npcs/&lt;world&gt;.json</c>) and by <c>Tw3.Tool npc-export</c>. Schema and what is verified: docs\NPCS.md. No engine dependency.
/// </summary>
public static class NpcExport
{
	const float MetresToInches = 39.3700787f;
	static void Bump( Dictionary<string, int> d, string key, int n = 1 ) => d[key] = d.GetValueOrDefault( key ) + n;

	public static List<string> LayersOf( BundleIndex index, string worldPath, string prefix )
	{
		var world = W2World.Parse( index.Read( worldPath ) );
		return world.AllLayers()
			.Select( x => BundleIndex.NormalizePath( x.Layer.DepotPath ) )
			.Where( p => p.StartsWith( prefix, StringComparison.OrdinalIgnoreCase ) && index.TryGet( p, out _ ) )
			.Distinct( StringComparer.OrdinalIgnoreCase )
			.OrderBy( p => p, StringComparer.OrdinalIgnoreCase )
			.ToList();
	}



	// ---------------------------------------------------------------- census and export

	/// <summary>A spawn point candidate: a world position (RED matrix, 12 floats) that a spawn tag resolves to.</summary>
	sealed record Point( string Layer, string Kind, string Entity, float[] Matrix, string? Job );

	/// <summary>One creature of a spawn tree (CCreatureEntry) with its resolved template and the tags it spawns at.</summary>
	sealed record CreatureSpawn( string Template, string Definition, IReadOnlyList<string> Tags, int QuantityMin, int QuantityMax, bool Conditional, string Tree );

	/// <summary>A spawn tree file's chunks (embedded in a layer or external) with its creature definitions by name.</summary>
	sealed class TreeFile
	{
		public required Cr2wFile File { get; init; }
		public required string Path { get; init; }
		public Dictionary<string, string> Definitions { get; } = new( StringComparer.Ordinal );
	}

	/// <summary>Everything the census of one world needs, loaded once.</summary>
	sealed class WorldCensus
	{
		public List<(string Path, W2Layer Layer, Cr2wFile File)> Layers { get; } = [];
		public Dictionary<string, List<Point>> PointsByTag { get; } = new( StringComparer.OrdinalIgnoreCase );
		public Dictionary<string, TreeFile?> Trees { get; } = new( StringComparer.OrdinalIgnoreCase );
		public List<(string Layer, string Community, string Tree, CreatureSpawn Spawn)> Spawns { get; } = [];
		public List<(string Layer, LayerEntity Entity)> DirectEntities { get; } = [];
		public int TreesWithoutDefinition;
		public int SpawnsUnresolved;
		public HashSet<string> EntityTypes { get; } = [];
	}

	static Cr2wStruct? Read( Cr2wFile f, int chunk ) { try { return Cr2wReader.ReadChunk( f, f.Chunks[chunk], out _ ); } catch ( InvalidDataException ) { return null; } }

	/// <summary>A RED transform read from a chunk's transform struct (the same fields as <c>RedTransform.Read</c>, which is internal to Tw3.Core).</summary>
	static RedTransform ReadTransform( Cr2wStruct? s )
	{
		var t = s?.Get<Cr2wStruct>( "transform" );
		if ( t is null ) return RedTransform.Identity;
		static float[] Triple( Cr2wArray? a, float fill ) => a is { Items.Count: 3 } ? [.. a.Items.Select( v => (float)((Cr2wScalar)v).Real )] : [fill, fill, fill];
		var tr = Triple( t.Get<Cr2wArray>( "translation" ), 0 );
		var ro = Triple( t.Get<Cr2wArray>( "rotation" ), 0 );
		var sc = Triple( t.Get<Cr2wArray>( "scale" ), 1 );
		return new RedTransform( tr[0], tr[1], tr[2], ro[0], ro[1], ro[2], sc[0], sc[1], sc[2] );
	}

	static string? ImportOrText( Cr2wFile f, Cr2wValue? v ) => v switch
	{
		Cr2wScalar { Text: not null } sc => sc.Text,
		Cr2wScalar sc when sc.Integer < 0 && -sc.Integer <= f.Imports.Count => f.Imports[(int)(-sc.Integer) - 1].Path,
		_ => null,
	};

	static IEnumerable<string> Texts( Cr2wStruct? s, string name ) => s?.Get<Cr2wArray>( name )?.Items.OfType<Cr2wScalar>().Select( x => x.Text ?? "" ).Where( x => x.Length > 0 ) ?? [];

	/// <summary>Chunk ids (0-based) referenced by a pointer or handle, in a property tree (positive ids are chunks; negative ids are imports).</summary>
	static void CollectRefs( Cr2wValue v, string typeName, List<int> into )
	{
		switch ( v )
		{
			case Cr2wScalar sc when ( typeName.Contains( "ptr:" ) || typeName.Contains( "handle:" ) ) && sc.Integer > 0:
				into.Add( (int)sc.Integer - 1 );
				break;
			case Cr2wStruct s:
				foreach ( var f in s.Fields ) CollectRefs( f.Value, f.TypeName, into );
				break;
			case Cr2wArray a:
				foreach ( var item in a.Items ) CollectRefs( item, a.ElementType, into );
				break;
		}
	}

	static readonly HashSet<string> ConditionalTypes = ["CSpawnTreeConditionNode", "CSpawnTreeQuestNode", "CSpawnTreeQuestPhase", "CSpawnTreeTimetableEntry"];
	static readonly HashSet<string> StopTypes = ["CLayer", "CSectorData", "CEncounter", "CEncounterCreatureDefinition"];

	/// <summary>Loads an external .spawntree (cached), with its creature definitions (name to entity template).</summary>
	static TreeFile? LoadTree( BundleIndex index, WorldCensus w, string path )
	{
		var key = BundleIndex.NormalizePath( path );
		if ( w.Trees.TryGetValue( key, out var cached ) ) return cached;
		TreeFile? tf = null;
		if ( index.TryGet( key, out var e ) )
		{
			try
			{
				var file = Cr2wFile.Parse( e.Bundle.Read( e ) );
				tf = new TreeFile { File = file, Path = key };
				AddDefinitions( tf );
			}
			catch ( InvalidDataException ) { }
		}

		w.Trees[key] = tf;
		return tf;
	}

	static void AddDefinitions( TreeFile tf )
	{
		for ( var i = 0; i < tf.File.Chunks.Count; i++ )
		{
			if ( tf.File.Chunks[i].TypeName != "CEncounterCreatureDefinition" ) continue;
			var s = Read( tf.File, i );
			if ( s is null ) continue;
			var name = s.Get<Cr2wScalar>( "definitionName" )?.Text;
			var template = ImportOrText( tf.File, s.Get( "entityTemplate" ) );
			if ( name is not null && template is not null ) tf.Definitions[name] = BundleIndex.NormalizePath( template );
		}
	}

	/// <summary>Walks a spawn tree from a root chunk and records its CCreatureEntry chunks; CSpawnTreeIncludeTreeNode (external .spawntree) is followed.</summary>
	static List<CreatureSpawn> WalkTree( BundleIndex index, WorldCensus w, TreeFile tf, int root, Dictionary<string, string>? extraDefinitions, bool conditionalRoot, int depth )
	{
		var result = new List<CreatureSpawn>();
		if ( depth > 4 ) return result;
		var file = tf.File;

		// The tree's own creature definitions (its root's creatureDefinition array) take precedence over the file-wide names.
		var local = new Dictionary<string, string>( StringComparer.Ordinal );
		if ( Read( file, root )?.Get<Cr2wArray>( "creatureDefinition" ) is { } defArray )
			foreach ( var item in defArray.Items.OfType<Cr2wScalar>() )
			{
				if ( item.Integer <= 0 || item.Integer > file.Chunks.Count ) continue;
				var d = Read( file, (int)item.Integer - 1 );
				var name = d?.Get<Cr2wScalar>( "definitionName" )?.Text;
				var template = d is null ? null : ImportOrText( file, d.Get( "entityTemplate" ) );
				if ( name is not null && template is not null ) local[name] = BundleIndex.NormalizePath( template );
			}

		var seen = new HashSet<int>();
		var stack = new Stack<(int Chunk, bool Conditional)>();
		stack.Push( (root, conditionalRoot) );
		while ( stack.Count > 0 )
		{
			var (c, cond) = stack.Pop();
			if ( c < 0 || c >= file.Chunks.Count || !seen.Add( c ) ) continue;
			var type = file.Chunks[c].TypeName;
			if ( c != root && StopTypes.Contains( type ) ) continue;
			var s = Read( file, c );
			if ( s is null ) continue;
			cond |= ConditionalTypes.Contains( type );

			if ( type == "CCreatureEntry" )
			{
				var name = s.Get<Cr2wScalar>( "creatureDefinition" )?.Text ?? "";
				var template = local.GetValueOrDefault( name ) ?? tf.Definitions.GetValueOrDefault( name ) ?? extraDefinitions?.GetValueOrDefault( name );
				var spawner = s.Get<Cr2wStruct>( "baseSpawner" );
				var tags = Texts( spawner, "tags" ).ToList();
				var qmin = (int)(s.Get<Cr2wScalar>( "quantityMin" )?.Integer ?? 1);
				var qmax = (int)(s.Get<Cr2wScalar>( "quantityMax" )?.Integer ?? qmin);
				if ( template is null ) w.SpawnsUnresolved++;
				else result.Add( new CreatureSpawn( template, name, tags, qmin, qmax, cond, tf.Path ) );
			}

			if ( type == "CSpawnTreeIncludeTreeNode" )
			{
				var ext = ImportOrText( file, s.Get( "spawnTree" ) );
				var inner = ext is null ? null : LoadTree( index, w, ext );
				if ( inner is not null && inner.File.Chunks.Count > 0 )
					result.AddRange( WalkTree( index, w, inner, 0, tf.Definitions, cond, depth + 1 ) );
			}

			var refs = new List<int>();
			foreach ( var fld in s.Fields ) CollectRefs( fld.Value, fld.TypeName, refs );
			foreach ( var r in refs )
				if ( r >= 0 && r < file.Chunks.Count && !StopTypes.Contains( file.Chunks[r].TypeName ) && !w.EntityTypes.Contains( file.Chunks[r].TypeName ) )
					stack.Push( (r, cond) );
		}

		return result;
	}

	static float[] Matrix( RedTransform t ) => t.ToMatrix();

	/// <summary>Loads the world: layers, the spawn point index (entity tags and point components), encounters with their spawn trees, and the direct entities.</summary>
	static WorldCensus Census( BundleIndex index, string worldPath, string prefix )
	{
		var w = new WorldCensus();
		foreach ( var lp in LayersOf( index, worldPath, prefix ) )
		{
			var bytes = index.Read( lp );
			try { w.Layers.Add( (lp, W2Layer.Parse( bytes ), Cr2wFile.Parse( bytes )) ); }
			catch ( InvalidDataException ) { }
		}

		foreach ( var (_, layer, _) in w.Layers )
			foreach ( var e in layer.Entities ) w.EntityTypes.Add( e.TypeName );

		var pointTypes = new HashSet<string> { "CSpawnPointComponent", "CWayPointComponent", "CWanderPointComponent", "CActionPointComponent" };
		foreach ( var (lp, layer, file) in w.Layers )
		{
			// Pre-index point component chunks by ParentId once per layer: O(C) instead of O(E * C).
			Dictionary<uint, List<int>>? pointsByParent = null;
			for ( var i = 0; i < file.Chunks.Count; i++ )
			{
				var c = file.Chunks[i];
				if ( c.ParentId == 0 || !pointTypes.Contains( c.TypeName ) ) continue;
				pointsByParent ??= new Dictionary<uint, List<int>>();
				if ( !pointsByParent.TryGetValue( c.ParentId, out var list ) ) pointsByParent[c.ParentId] = list = [];
				list.Add( i );
			}

			foreach ( var e in layer.Entities )
			{
				var entityMatrix = Matrix( e.Transform );
				var entityName = e.TypeName;
				if ( e.Template is not null ) w.DirectEntities.Add( (lp, e) );

				// Point components of the entity (parent id = entity chunk id) first, so a point of the same entity keeps the component's kind.
				if ( pointsByParent is not null && pointsByParent.TryGetValue( (uint)(e.ChunkIndex + 1), out var pointChunks ) )
				{
					foreach ( var i in pointChunks )
					{
						var c = file.Chunks[i];
						var s = Read( file, i );
						if ( s is null ) continue;
						var local = Matrix( ReadTransform( s ) );
						var m = RedTransform.Combine( local, entityMatrix );
						string? job = null;
						if ( c.TypeName == "CActionPointComponent" ) job = ImportOrText( file, s.Get( "jobTreeRes" ) );
						foreach ( var t in Texts( s, "tags" ) )
							AddPoint( w, t, new Point( lp, c.TypeName, e.Template ?? entityName, m, job ) );
					}
				}

				foreach ( var t in e.Tags )
					AddPoint( w, t, new Point( lp, "entityTag:" + entityName, e.Template ?? entityName, entityMatrix, null ) );
			}
		}

		// Encounters (CEncounter) with their embedded spawn trees, and the external trees they include.
		foreach ( var (lp, layer, file) in w.Layers )
		{
			foreach ( var e in layer.Entities.Where( x => x.TypeName == "CEncounter" ) )
			{
				var s = Read( file, e.ChunkIndex );
				if ( s is null ) continue;
				var community = string.Join( ",", e.Tags );

				// The encounter's own creature definitions (its creatureDefinition array): names are only unique inside one encounter.
				var encounterDefs = new Dictionary<string, string>( StringComparer.Ordinal );
				if ( s.Get<Cr2wArray>( "creatureDefinition" ) is { } defs )
					foreach ( var item in defs.Items.OfType<Cr2wScalar>() )
					{
						if ( item.Integer <= 0 || item.Integer > file.Chunks.Count ) continue;
						var d = Read( file, (int)item.Integer - 1 );
						var name = d?.Get<Cr2wScalar>( "definitionName" )?.Text;
						var template = d is null ? null : ImportOrText( file, d.Get( "entityTemplate" ) );
						if ( name is not null && template is not null ) encounterDefs[name] = BundleIndex.NormalizePath( template );
					}

				var tf = new TreeFile { File = file, Path = lp };
				foreach ( var (k, v) in encounterDefs ) tf.Definitions[k] = v;
				var root = s.Get( "spawnTree" );
				List<CreatureSpawn> spawns;
				if ( root is Cr2wScalar { Integer: > 0 } r )
					spawns = WalkTree( index, w, tf, (int)r.Integer - 1, null, false, 0 );
				else
				{
					var ext = ImportOrText( file, root );
					var inner = ext is null ? null : LoadTree( index, w, ext );
					spawns = inner is null ? [] : WalkTree( index, w, inner, 0, encounterDefs, false, 0 );
				}

				if ( spawns.Count == 0 ) w.TreesWithoutDefinition++;
				foreach ( var sp in spawns ) w.Spawns.Add( (lp, community, sp.Tree, sp) );
			}
		}

		return w;
	}

	static void AddPoint( WorldCensus w, string tag, Point p )
	{
		if ( !w.PointsByTag.TryGetValue( tag, out var list ) ) w.PointsByTag[tag] = list = [];
		list.Add( p );
	}

	/// <summary>One served record: a character at a world position (engine coordinates, inches) with its source and the animation hints. Schema in docs\NPCS.md.</summary>
	public sealed record NpcRecord(
		string Template,
		float X, float Y, float Z,
		float RedX, float RedY, float RedZ,
		float YawDegrees, float EngineYawDegrees,
		string Source, string Layer, string? EncounterLayer, string? Community, string? SpawnTree, string? Definition,
		IReadOnlyList<string> SpawnTags, int QuantityMin, int QuantityMax, bool Conditional,
		string? Rig, bool PrefabReady, string? IdleJob, IReadOnlyList<string> IdleAnims, string? Appearance );

	/// <summary>Per-template facts from the character assembler (cached).</summary>
	sealed record TemplateInfo( string? Rig, string ComponentType, bool RigParses, bool Character, bool PrefabReady, int Parts, int AnimSets, string? BodySet, int Appearances );


	static readonly string[] NonCharacterPrefixes =
	[
		"environment/",
		"items/",
		"fx/",
		"levels/",
		"engine/",
		"gameplay/containers/",
		"gameplay/items/",
		"gameplay/devices/",
		"gameplay/focus_clues/",
		"gameplay/globals/",
		"gameplay/interactive/",
		"gameplay/mechanics/",
		"gameplay/triggers/",
	];

	static readonly string[] NonCharacterSegments =
	[
		"/environment/",
		"/items/",
		"/fx/",
		"/levels/",
		"/containers/",
	];

	/// <summary>Fast path filter for direct layer entities: skips obvious non-character templates (props, herbs, doors, fx, containers) before invoking <see cref="CharacterAssembler"/>.</summary>
	static bool IsNonCharacterTemplate( string template )
	{
		var norm = BundleIndex.NormalizePath( template );
		foreach ( var prefix in NonCharacterPrefixes )
			if ( norm.StartsWith( prefix, StringComparison.OrdinalIgnoreCase ) ) return true;
		foreach ( var segment in NonCharacterSegments )
			if ( norm.Contains( segment, StringComparison.OrdinalIgnoreCase ) ) return true;
		return false;
	}

	/// <summary>Fast template classifier used when diagnostic logging is disabled: resolves only the primary rig and whether any anim set matches its bone count, avoiding full <see cref="CharacterAssembler"/> (GameDefs XMLs, equipment items, appearances, and full clip decoding).</summary>
	sealed class FastTemplateClassifier
	{
		readonly BundleIndex _index;
		readonly EntityLibrary _library;
		readonly Dictionary<string, TemplateInfo> _cache = new( StringComparer.OrdinalIgnoreCase );
		readonly Dictionary<string, int> _rigBones = new( StringComparer.OrdinalIgnoreCase );
		readonly Dictionary<string, List<(string Component, string SetPath)>> _fileAnimSets = new( StringComparer.OrdinalIgnoreCase );
		readonly Dictionary<string, int> _animSetBones = new( StringComparer.OrdinalIgnoreCase );

		public FastTemplateClassifier( BundleIndex index )
		{
			_index = index;
			_library = new EntityLibrary( path =>
			{
				var key = BundleIndex.NormalizePath( path );
				return index.TryGet( key, out var entry ) ? entry.Bundle.Read( entry ) : null;
			} );
		}

		public TemplateInfo Classify( string template )
		{
			var key = BundleIndex.NormalizePath( template );
			if ( _cache.TryGetValue( key, out var cached ) )
				return cached;

			var info = ClassifyCore( key );
			_cache[key] = info;
			return info;
		}

		static bool IsAgent( string type ) => type.Contains( "MovingAgent", StringComparison.Ordinal ) || type.Contains( "MovingPhysicalAgent", StringComparison.Ordinal );

		TemplateInfo ClassifyCore( string key )
		{
			try
			{
				if ( _library.Get( key ) is null )
					return new TemplateInfo( null, "", false, false, false, 0, 0, null, 0 );

				var parts = _library.Resolve( key, null );
				(string Name, string TypeName, string RigPath, bool HasParent)? primary = null;
				(string Name, string TypeName, string RigPath, bool HasParent)? rootFallback = null;
				(string Name, string TypeName, string RigPath, bool HasParent)? firstFallback = null;

				foreach ( var part in parts )
				{
					var c = part.Component;
					var rig = c.Skeleton();
					if ( rig is null )
						continue;

					var entry = (c.Name, c.TypeName, BundleIndex.NormalizePath( rig ), c.TransformParentChunk >= 0);
					if ( IsAgent( c.TypeName ) )
					{
						primary = entry;
						break;
					}

					if ( rootFallback is null && !entry.Item4 )
						rootFallback = entry;
					firstFallback ??= entry;
				}

				primary ??= rootFallback ?? firstFallback;
				if ( primary is not { } p )
					return new TemplateInfo( null, "", false, false, false, 0, 0, null, 0 );

				var bones = RigBoneCount( p.RigPath );
				var character = (p.TypeName is "CMovingPhysicalAgentComponent" or "CMovingAgentComponent") && bones > 0;
				var prefabReady = bones > 0 && HasMatchingAnimSet( key, p.Name, bones );
				return new TemplateInfo( p.RigPath, p.TypeName, bones > 0, character, prefabReady, 0, 0, null, 0 );
			}
			catch ( Exception ex ) when ( ex is InvalidDataException or OutOfMemoryException or ArgumentException or IndexOutOfRangeException or InvalidCastException or KeyNotFoundException )
			{
				return new TemplateInfo( null, "", false, false, false, 0, 0, null, 0 );
			}
		}

		int RigBoneCount( string rigPath )
		{
			if ( _rigBones.TryGetValue( rigPath, out var cached ) )
				return cached;

			var count = -1;
			if ( _index.TryGet( rigPath, out var entry ) )
			{
				try { count = W2Rig.Parse( entry.Bundle.Read( entry ) ).BoneNames.Count; }
				catch ( InvalidDataException ) { }
			}

			return _rigBones[rigPath] = count;
		}

		bool HasMatchingAnimSet( string rootTemplate, string primaryComponent, int rigBones )
		{
			var seenFiles = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
			var seenSets = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
			var stack = new Stack<(string Path, int Depth)>();
			stack.Push( (rootTemplate, 0) );

			while ( stack.Count > 0 )
			{
				var (path, depth) = stack.Pop();
				if ( depth > 12 || !seenFiles.Add( path ) || _library.Get( path ) is not { } t )
					continue;

				foreach ( var (comp, setPath) in ReadFileAnimSets( path ) )
				{
					if ( comp != primaryComponent || !seenSets.Add( setPath ) )
						continue;

					if ( AnimSetBoneCount( setPath ) == rigBones )
						return true;
				}

				for ( var i = t.Includes.Count - 1; i >= 0; i-- )
					stack.Push( (BundleIndex.NormalizePath( t.Includes[i] ), depth + 1) );
			}

			return false;
		}

		List<(string Component, string SetPath)> ReadFileAnimSets( string path )
		{
			if ( _fileAnimSets.TryGetValue( path, out var cached ) )
				return cached;

			var list = new List<(string Component, string SetPath)>();
			_fileAnimSets[path] = list;
			if ( !_index.TryGet( path, out var entry ) )
				return list;

			try
			{
				var bytes = entry.Bundle.Read( entry );
				if ( !Cr2wFile.IsCr2w( bytes ) )
					return list;

				var file = Cr2wFile.Parse( bytes );
				for ( var i = 0; i < file.Chunks.Count; i++ )
				{
					var type = file.Chunks[i].TypeName;
					if ( type is not ("CAnimAnimsetsParam" or "CAnimatedComponent" or "CMovingAgentComponent" or "CMovingPhysicalAgentComponent") )
						continue;

					var s = Read( file, i );
					if ( s is null )
						continue;

					var animSets = s.Get<Cr2wArray>( "animationSets" )?.Items;
					if ( animSets is not { Count: > 0 } )
						continue;

					var compName = type == "CAnimAnimsetsParam"
						? (s.Get<Cr2wScalar>( "componentName" )?.Text ?? "")
						: (s.Get<Cr2wScalar>( "name" )?.Text ?? "");

					foreach ( var h in animSets )
						if ( ImportOrText( file, h ) is { Length: > 0 } p )
							list.Add( (compName, BundleIndex.NormalizePath( p )) );
				}
			}
			catch ( Exception ex ) when ( ex is InvalidDataException or ArgumentOutOfRangeException or IndexOutOfRangeException ) { }

			return list;
		}

		int AnimSetBoneCount( string setPath )
		{
			if ( _animSetBones.TryGetValue( setPath, out var cached ) )
				return cached;

			var count = -1;
			if ( _index.TryGet( setPath, out var entry ) )
			{
				try
				{
					var set = W2Anims.Parse( entry.Bundle.Read( entry ) );
					foreach ( var a in set.Animations )
					{
						if ( a.BoneCount > 0 && a.FrameCount > 0 )
						{
							count = a.BoneCount;
							break;
						}
					}
				}
				catch ( Exception ex ) when ( ex is InvalidDataException or ArgumentException or IndexOutOfRangeException ) { }
			}

			return _animSetBones[setPath] = count;
		}
	}

	static TemplateInfo Info( BundleIndex index, CharacterAssembler assembler, Dictionary<string, TemplateInfo> cache, string template )
	{
		var key = BundleIndex.NormalizePath( template );
		if ( cache.TryGetValue( key, out var info ) ) return info;
		var a = assembler.Assemble( key, null );
		if ( a is null || a.Unreadable || a.Primary is null )
			info = new TemplateInfo( null, "", false, false, false, a?.Parts.Count ?? 0, a?.AnimSets.Count ?? 0, null, a?.Appearances.Count ?? 0 );
		else
		{
			var p = a.Primary;
			int bones = -1;
			if ( p.RigExists && index.TryGet( p.RigPath, out _ ) )
			{
				try { bones = W2Rig.Parse( index.Read( p.RigPath ) ).BoneNames.Count; } catch ( InvalidDataException ) { }
			}

			var character = (p.ComponentType is "CMovingPhysicalAgentComponent" or "CMovingAgentComponent") && bones > 0;
			var body = character ? assembler.BodySetCandidates( a ).FirstOrDefault()?.Path : null;
			info = new TemplateInfo( p.RigPath, p.ComponentType, bones > 0, character, body is not null, a.Parts.Count, a.AnimSets.Count, body, a.Appearances.Count );
		}

		cache[key] = info;
		return info;
	}

	static readonly Dictionary<string, List<string>> JobAnims = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>The animation names of a .w2job (CJobAction.animName), the idle and work animations an action point plays.</summary>
	static List<string> ReadJobAnims( BundleIndex index, string? path )
	{
		if ( path is null ) return [];
		if ( JobAnims.TryGetValue( path, out var cached ) ) return cached;
		var list = new List<string>();
		if ( index.TryGet( path, out var e ) )
		{
			try
			{
				var f = Cr2wFile.Parse( e.Bundle.Read( e ) );
				for ( var i = 0; i < f.Chunks.Count; i++ )
					if ( f.Chunks[i].TypeName == "CJobAction" && Read( f, i )?.Get<Cr2wScalar>( "animName" )?.Text is { Length: > 0 } a && !list.Contains( a ) ) list.Add( a );
			}
			catch ( InvalidDataException ) { }
		}

		JobAnims[path] = list;
		return list;
	}

	/// <summary>Communities (.w2comm) whose story phases name a spawn point tag this world has.</summary>
	static (int Files, int Entries, int Templates, List<string> Names) Communities( BundleIndex index, WorldCensus w )
	{
		var names = new List<string>();
		var templates = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		int files = 0, entries = 0;
		foreach ( var (path, e) in index.Files.Where( f => f.Key.EndsWith( ".w2comm", StringComparison.OrdinalIgnoreCase ) ) )
		{
			W2Community c;
			try { c = W2Community.Parse( e.Bundle.Read( e ) ); }
			catch ( Exception ex ) when ( ex is InvalidDataException or ArgumentOutOfRangeException or IndexOutOfRangeException ) { continue; }

			var hit = false;
			foreach ( var entry in c.Entries )
				foreach ( var ph in entry.Phases )
					if ( ph.SpawnPointTags.Any( w.PointsByTag.ContainsKey ) )
					{
						hit = true;
						entries++;
						foreach ( var ent in entry.Entities ) if ( ent.TemplatePath is not null ) templates.Add( ent.TemplatePath );
					}

			if ( hit ) { files++; names.Add( path ); }
		}

		return (files, entries, templates.Count, names);
	}

	/// <summary>Census of one world (<paramref name="worldPath"/> is its .w2w, <paramref name="prefix"/> the folder of its layers): the records of docsNPCS.md section 3. Counts and per-template lines go to <paramref name="log"/>.</summary>
	public static List<NpcRecord> Build( BundleIndex index, string worldPath, string prefix, TextWriter log )
	{
		var w = Census( index, worldPath, prefix );
		var logEnabled = !ReferenceEquals( log, TextWriter.Null );
		var assembler = logEnabled ? new CharacterAssembler( index ) : null;
		var fast = logEnabled ? null : new FastTemplateClassifier( index );
		var infos = new Dictionary<string, TemplateInfo>( StringComparer.OrdinalIgnoreCase );
		var records = new List<NpcRecord>();
		var distinctTemplates = new HashSet<string>( StringComparer.OrdinalIgnoreCase );

		TemplateInfo GetInfo( string template ) => fast is not null ? fast.Classify( template ) : Info( index, assembler!, infos, template );

		// 1. Entities placed in the layers with a template that is a character (moving agent with a readable skeleton).
		int directCharacters = 0, directRigged = 0;
		foreach ( var (lp, e) in w.DirectEntities )
		{
			if ( IsNonCharacterTemplate( e.Template! ) ) continue;
			var info = GetInfo( e.Template! );
			if ( info.Rig is not null ) directRigged++;
			if ( !info.Character ) continue;
			directCharacters++;
			var m = Matrix( e.Transform );
			distinctTemplates.Add( e.Template! );
			records.Add( Record( e.Template!, m, "layerEntity", lp, null, null, null, null, e.Tags, 1, 1, false, info, null, index ) );
		}

		// 2. Encounter spawns: each creature of each spawn tree at the spawn points (action points, spawn points, waypoints) its tags name.
		int spawnRows = 0, spawnsNoPoint = 0, spawnsWithPoints = 0, tagsWithoutPoint = 0;
		var unmatchedTags = new Dictionary<string, int>();
		var creatureTemplates = new Dictionary<string, int>( StringComparer.OrdinalIgnoreCase );
		var spawnsPerTemplate = new Dictionary<string, int>( StringComparer.OrdinalIgnoreCase );
		var treesPerTemplate = new Dictionary<string, HashSet<string>>( StringComparer.OrdinalIgnoreCase );
		var seenSpawn = new HashSet<(string, int, int, int)>();
		int mergedDuplicates = 0;
		foreach ( var (lp, community, tree, sp) in w.Spawns )
		{
			Bump( creatureTemplates, sp.Template );
			var info = GetInfo( sp.Template );
			if ( !treesPerTemplate.TryGetValue( sp.Template, out var trees ) ) treesPerTemplate[sp.Template] = trees = [];
			trees.Add( tree );
			var points = sp.Tags.SelectMany( t => w.PointsByTag.TryGetValue( t, out var l ) ? l : [] ).ToList();
			foreach ( var t in sp.Tags.Where( t => !w.PointsByTag.ContainsKey( t ) ) ) { tagsWithoutPoint++; Bump( unmatchedTags, t ); }
			if ( points.Count == 0 ) { spawnsNoPoint++; continue; }
			spawnsWithPoints++;
			foreach ( var p in points.DistinctBy( p => (p.Layer, p.Kind, (int)MathF.Round( p.Matrix[9] * 100 ), (int)MathF.Round( p.Matrix[10] * 100 ), (int)MathF.Round( p.Matrix[11] * 100 )) ) )
			{
				// The same template at the same point from another tree entry is one spawn candidate.
				if ( !seenSpawn.Add( (BundleIndex.NormalizePath( sp.Template ), (int)MathF.Round( p.Matrix[9] * 10 ), (int)MathF.Round( p.Matrix[10] * 10 ), (int)MathF.Round( p.Matrix[11] * 10 )) ) ) { mergedDuplicates++; continue; }
				spawnRows++;
				Bump( spawnsPerTemplate, sp.Template );
				distinctTemplates.Add( sp.Template );
				records.Add( Record( sp.Template, p.Matrix, "spawn:" + p.Kind, p.Layer, lp, community, tree, sp.Definition, sp.Tags, sp.QuantityMin, sp.QuantityMax, sp.Conditional, info, p.Job, index ) );
			}
		}

		if ( !logEnabled )
			return records;

		log.WriteLine( $"  spawn candidates merged as duplicates (same template, same point, another tree entry): {mergedDuplicates}" );


		log.WriteLine( $"world {worldPath}: {w.Layers.Count} layers parsed, {w.DirectEntities.Count} entities with a template, {w.Spawns.Count} spawn tree creature entries from {w.Spawns.Select( s => s.Layer ).Distinct().Count()} layers' encounters" );
		log.WriteLine( $"  (1) direct layer entities: {directCharacters} characters (moving agent, rig parses) of {w.DirectEntities.Count}; {directRigged} with any readable skeleton" );
		foreach ( var g in w.DirectEntities.Select( d => (d.Entity, Info: GetInfo( d.Entity.Template! )) ).Where( x => x.Info.Rig is not null ).GroupBy( x => x.Info.ComponentType ) )
		{
			log.WriteLine( $"      rigged direct entities via {g.Key}: {g.Count()} entities, {g.Select( x => x.Entity.Template ).Distinct().Count()} templates" );
			foreach ( var (e, _) in g.Take( 3 ) )
				log.WriteLine( $"        e.g. {e.Template} [{e.TypeName}] red ({e.Transform.X:F1}, {e.Transform.Y:F1}, {e.Transform.Z:F1}) in {w.DirectEntities.First( d => d.Entity == e ).Layer}" );
		}
		log.WriteLine( $"  (2) spawn trees: creature entries {w.Spawns.Count}, template resolved; entries with no spawn point for their tags {spawnsNoPoint}, with >= 1 point {spawnsWithPoints}; unresolved creature definitions {w.SpawnsUnresolved}; encounters with no creature {w.TreesWithoutDefinition}" );
		log.WriteLine( $"      spawn point records (one per distinct point): {spawnRows}; tags with no point in this world: {tagsWithoutPoint} distinct {unmatchedTags.Count}" );
		foreach ( var (k, n) in unmatchedTags.OrderByDescending( x => x.Value ).Take( 6 ) ) log.WriteLine( $"        no point: {n}x {k}" );
		log.WriteLine( $"  point index: {w.PointsByTag.Count} distinct tags, {w.PointsByTag.Values.Sum( l => l.Count )} points; kinds: " + string.Join( ", ", w.PointsByTag.Values.SelectMany( l => l ).GroupBy( p => p.Kind ).OrderByDescending( g => g.Count() ).Select( g => $"{g.Key} {g.Count()}" ) ) );
		var distinctCreatures = creatureTemplates.Keys.ToList();
		int withRig = distinctCreatures.Count( t => GetInfo( t ).Rig is not null );
		int rigParses = distinctCreatures.Count( t => GetInfo( t ).RigParses );
		int prefab = distinctCreatures.Count( t => GetInfo( t ).PrefabReady );
		int chars = distinctCreatures.Count( t => GetInfo( t ).Character );
		log.WriteLine( $"  creature templates in spawn trees: {distinctCreatures.Count} distinct; with a skeleton {withRig}, rig parses {rigParses}, moving-agent character {chars}, prefab-ready (body anim set) {prefab}" );
		log.WriteLine( $"  records: {records.Count} (direct {directCharacters}, spawn {spawnRows}); distinct templates in records {distinctTemplates.Count}" );
		log.WriteLine( "  top templates by spawn candidates (behaviours: CBehTree imports of the trees that spawn it; job anims: CJobAction.animName of the action points it spawns at):" );
		foreach ( var (k, n) in spawnsPerTemplate.OrderByDescending( x => x.Value ).Take( 12 ) )
		{
			var i = GetInfo( k );
			log.WriteLine( $"    {n,5}  {k}  rig {i.Rig ?? "-"} ({i.ComponentType}), parts {i.Parts}, anim sets {i.AnimSets}, body {i.BodySet ?? "-"}" );
			var behs = treesPerTemplate[k].SelectMany( t => BehTrees( w, t ) ).Distinct().Take( 4 );
			var anims = records.Where( r => r.Template.Equals( k, StringComparison.OrdinalIgnoreCase ) ).SelectMany( r => r.IdleAnims ).Distinct().Take( 4 );
			log.WriteLine( $"           behaviours: {string.Join( ", ", behs )}; job anims: {string.Join( ", ", anims )}" );
		}

		var comm = Communities( index, w );
		log.WriteLine( $"  external spawn trees reached: {w.Trees.Count( t => t.Value is not null )} (of {index.Files.Keys.Count( k => k.EndsWith( ".spawntree", StringComparison.OrdinalIgnoreCase ) )} .spawntree in the bundles)" );
		log.WriteLine( $"  communities (.w2comm) with a story phase on a spawn point tag of this world: {comm.Files} files, {comm.Entries} phase entries, {comm.Templates} distinct templates" );
		foreach ( var name in comm.Names ) log.WriteLine( $"    {name}" );
		log.WriteLine( $"  community layers (under community/): {w.Layers.Count( l => l.Path.Contains( "/community/", StringComparison.OrdinalIgnoreCase ) )} of {w.Layers.Count}" );
		log.WriteLine( $"  (layers with a CEncounter: {w.Layers.Count( l => l.Layer.Entities.Any( e => e.TypeName == "CEncounter" ) )})" );
		// Work and idle hints: action point job trees (CActionPointComponent.jobTreeRes -> .w2job, its CJobAction.animName) and the work categories of the spawn trees' work generators.
		var jobs = new Dictionary<string, int>( StringComparer.OrdinalIgnoreCase );
		var jobAnimNames = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		var workCategories = new Dictionary<string, int>( StringComparer.OrdinalIgnoreCase );
		int workGenerators = 0;
		foreach ( var (_, layer, file) in w.Layers )
			for ( var i = 0; i < file.Chunks.Count; i++ )
			{
				var c = file.Chunks[i];
				if ( c.TypeName == "CActionPointComponent" && Read( file, i )?.Get( "jobTreeRes" ) is { } jr && ImportOrText( file, jr ) is { } jp )
					Bump( jobs, BundleIndex.NormalizePath( jp ) );
				else if ( c.TypeName == "CWorkEntryGenerator" )
				{
					workGenerators++;
					if ( Read( file, i )?.Get<Cr2wArray>( "workCategories" ) is { } entries )
						foreach ( var entry in entries.Items.OfType<Cr2wStruct>() )
							foreach ( var cat in Texts( entry.Get<Cr2wStruct>( "workCategories" ), "categories" ) ) Bump( workCategories, cat );
				}
			}

		var animCount = 0;
		foreach ( var j in jobs.Keys ) foreach ( var a in ReadJobAnims( index, j ) ) { jobAnimNames.Add( a ); animCount++; }
		log.WriteLine( $"  action point job trees used by this world: {jobs.Count} distinct (.w2job), {jobAnimNames.Count} distinct CJobAction.animName; sample: {string.Join( ", ", jobAnimNames.Take( 8 ) )}" );
		log.WriteLine( $"  work generators in the world's spawn trees: {workGenerators}; work categories: " + string.Join( ", ", workCategories.OrderByDescending( x => x.Value ).Select( x => $"{x.Key} {x.Value}" ) ) );

		return records;
	}

	/// <summary>The served JSON text: camel-cased records (<see cref="NpcRecord"/>), docs\NPCS.md.</summary>
	public static string ToJson( IReadOnlyList<NpcRecord> records, bool indented ) => JsonSerializer.Serialize( records, new JsonSerializerOptions { WriteIndented = indented, PropertyNamingPolicy = JsonNamingPolicy.CamelCase } );

	/// <summary>The .w2behtree imports of the file a spawn tree lives in (file level: the trees the file's creatures use, not per creature).</summary>
	static IEnumerable<string> BehTrees( WorldCensus w, string treePath )
	{
		var key = BundleIndex.NormalizePath( treePath );
		var file = w.Trees.GetValueOrDefault( key )?.File ?? w.Layers.FirstOrDefault( l => l.Path == key ).File;
		return file?.Imports.Where( i => i.ClassName == "CBehTree" ).Select( i => i.Path ) ?? [];
	}

	static NpcRecord Record( string template, float[] m, string source, string layer, string? encounterLayer, string? community, string? tree, string? definition,
		IEnumerable<string> tags, int qmin, int qmax, bool conditional, TemplateInfo info, string? job, BundleIndex index )
	{
		var x = m[9];
		var y = m[10];
		var z = m[11];
		var yaw = MathF.Atan2( m[1], m[0] ) * 180 / MathF.PI;
		var engineYaw = MathF.Atan2( -m[3], m[4] ) * 180 / MathF.PI;
		return new NpcRecord(
			BundleIndex.NormalizePath( template ),
			MathF.Round( y * MetresToInches, 3 ), MathF.Round( -x * MetresToInches, 3 ), MathF.Round( z * MetresToInches, 3 ),
			MathF.Round( x, 3 ), MathF.Round( y, 3 ), MathF.Round( z, 3 ),
			MathF.Round( yaw, 2 ), MathF.Round( engineYaw, 2 ),
			source, layer, encounterLayer, community, tree, definition,
			tags.ToList(), qmin, qmax, conditional,
			info.Rig, info.PrefabReady, job, ReadJobAnims( index, job ), null );
	}
}
