using System.Buffers.Binary;
using Tw3.Archive;
using Tw3.CR2W;

namespace Tw3.Formats;

/// <summary>How a mesh component of a character hangs on the entity (from its own attachment chain and the CAppearanceComponent's appearance attachments).</summary>
public enum PartAttach
{
	/// <summary>No attachment to a skeleton: drawn at its own transform (a skinned mesh without an attachment, e.g. an item body part, is still skinned to the owner).</summary>
	Free,
	/// <summary>CMeshSkinningAttachment or CAnimatedAttachment: skinned to the parent component's skeleton.</summary>
	Skinned,
	/// <summary>Hard attachment to a bone slot: follows one bone (needs a pose).</summary>
	Bone,
}

/// <summary>One mesh component that belongs to the character. <see cref="Source"/> is "entity", "appearance:&lt;name&gt;" or "item:&lt;item name&gt;".</summary>
public sealed record CharacterPart( string Name, string Source, string Mesh, string TemplatePath, PartAttach Attach, string AttachmentClass, string ParentComponent, string BoneSlot, float[] Matrix, bool MeshExists, bool Visible = true, string BoneName = "" );

/// <summary>A component that names a skeleton (CMovingPhysicalAgentComponent, CMovingAgentComponent, CAnimatedComponent).</summary>
public sealed record CharacterRig( string Component, string ComponentType, string RigPath, bool RigExists, bool HasParent );

/// <summary>An animation set named by a CAnimAnimsetsParam of the entity (or an included template). <see cref="Component"/> is the animated component the set belongs to.</summary>
public sealed record CharacterAnimSet( string Param, string Component, string Path, bool Exists );

/// <summary>A behavior graph instance slot (CAnimBehaviorsParam); the graphs are not decoded, the names are for information.</summary>
public sealed record CharacterBehavior( string Component, string Instance, string Graph );

/// <summary>A default equipment entry (CEquipmentDefinitionEntry) resolved through the item tables to an item entity template.</summary>
public sealed record CharacterItem( string Category, string Item, string? EquipTemplate, string? EntityPath );

/// <summary>Everything the mount needs to build a character prefab, resolved from a <c>.w2ent</c>. Nothing here is engine-specific.</summary>
public sealed class CharacterAssembly
{
	public string EntityPath { get; init; } = "";
	public string Appearance { get; init; } = "";
	public List<string> Appearances { get; init; } = [];
	/// <summary>The entity's own skeleton: the movement agent's, else the root animated component's. Null when the entity names none.</summary>
	public CharacterRig? Primary { get; set; }
	public List<CharacterRig> Rigs { get; } = [];
	public List<CharacterPart> Parts { get; } = [];
	public List<CharacterAnimSet> AnimSets { get; } = [];
	public List<CharacterBehavior> Behaviors { get; } = [];
	public List<CharacterItem> Items { get; } = [];
	/// <summary>Things that did not resolve (missing templates, items without a template, ...); one line each.</summary>
	public List<string> Problems { get; } = [];
	public int CollapsedSkipped { get; set; }
	/// <summary>The template or one it includes could not be parsed (nothing else is filled in).</summary>
	public bool Unreadable { get; init; }
	/// <summary>Parts that are in the list but whose component has drawable flags without DF_IsVisible (still listed, <see cref="CharacterPart.Visible"/> false).</summary>
	public int Hidden => Parts.Count( p => !p.Visible );
}

/// <summary>
/// Resolves a character entity template into a <see cref="CharacterAssembly"/>: the primary skeleton named by the entity, the mesh parts of the entity and its chosen appearance,
/// the default equipment (CEquipmentDefinition, through the item tables to the item entity's meshes), the animation sets and behavior slots. Reads templates through <see cref="EntityLibrary"/>.
/// </summary>
public sealed class CharacterAssembler
{
	/// <summary>
	/// The animation sets the body may use, best first. Only the listed sets (<see cref="CharacterAssembly.AnimSets"/>) of the primary component whose AnimLoader body skeleton
	/// has the rig's bone names in the rig's order (<see cref="PrimaryBoneNames"/>) are kept, ranked by <see cref="LocomotionSequences"/> (most first); ties keep the entity's declared order.
	/// The first one that loads becomes the body (the mount tries at most six). Sets that do not parse are left out and named in <see cref="CharacterAssembly.Problems"/>.
	/// </summary>
	public List<CharacterAnimSet> BodySetCandidates( CharacterAssembly a )
	{
		var rig = PrimaryBoneNames( a );
		if ( rig is null || rig.Length == 0 )
			return [];

		var fitting = new List<(CharacterAnimSet Set, int Locomotion)>();
		foreach ( var set in a.AnimSets.Where( s => s.Exists && ( a.Primary is null || s.Component == a.Primary.Component ) ) )
		{
			var info = SetInfo( set.Path );
			if ( !info.Parsed )
			{
				a.Problems.Add( $"{set.Path}: animation set does not parse (not a body candidate)" );
				continue;
			}

			if ( SameBones( info.BodyBones, rig ) )
				fitting.Add( (set, info.Locomotion) );
		}

		return fitting.OrderByDescending( f => f.Locomotion ).Select( f => f.Set ).ToList();
	}

	/// <summary>
	/// Locomotion-like sequence names of an animation set: animations with bones and frames whose name contains "walk", "run", "idle" or "locomotion" (case-insensitive).
	/// The body choice uses this count; the mount builds only the first 24 animations of a set (AnimLoader.MaxAnimations), so a count here is not a promise about that prefix.
	/// </summary>
	public int LocomotionSequences( string path ) => SetInfo( path ).Locomotion;

	static bool IsLocomotion( string name ) =>
		name.Contains( "walk", StringComparison.OrdinalIgnoreCase ) || name.Contains( "run", StringComparison.OrdinalIgnoreCase ) ||
		name.Contains( "idle", StringComparison.OrdinalIgnoreCase ) || name.Contains( "locomotion", StringComparison.OrdinalIgnoreCase );

	/// <summary>
	/// What the mount builds from one set. <c>ClipRig</c>/<c>ClipBones</c>: the rig the set's clip file is built on (ClipData.Build's pick, the bone names the animator matches
	/// clips to the body by). <c>BodyRig</c>/<c>BodyBones</c>: the rig the body model is built on (AnimLoader's pick). Empty when there is no pick.
	/// </summary>
	sealed record SetData( bool Parsed, int FirstBones, int Locomotion, string? ClipRig, string[] ClipBones, string? BodyRig, string[] BodyBones );

	readonly Dictionary<string, SetData> _setInfo = new( StringComparer.OrdinalIgnoreCase );

	SetData SetInfo( string path )
	{
		var key = BundleIndex.NormalizePath( path );
		if ( _setInfo.TryGetValue( key, out var known ) )
			return known;

		var info = new SetData( false, 0, 0, null, [], null, [] );
		try
		{
			var bytes = _read( path );
			if ( bytes is not null )
			{
				var set = W2Anims.Parse( bytes );
				var usable = set.Animations.Where( a => a.BoneCount > 0 && a.FrameCount > 0 ).ToList();
				var clip = ClipSkeleton( set, key );
				var body = BodySkeleton( usable, key );
				info = new SetData( true, usable.Count > 0 ? usable[0].BoneCount : 0, usable.Count( a => IsLocomotion( a.Name ) ), clip.Rig, clip.Bones, body.Rig, body.Bones );
			}
		}
		catch ( Exception )
		{
			// Left unparsed: the caller records it as a problem.
		}

		_setInfo[key] = info;
		return info;
	}

	/// <summary>Stops ClipData.Build once the rig of the clip file is known (the build would otherwise write the whole clip file).</summary>
	sealed class PickFound : Exception
	{
	}

	/// <summary>The rig and its bone names that <c>ClipData.Build</c> gives the set (the same pick the mount's clip loader makes, run up to the pick only).</summary>
	(string? Rig, string[] Bones) ClipSkeleton( W2Anims set, string key )
	{
		string? rig = null;
		string[] bones = [];
		byte[] Buffer( int n ) => _index.Read( $"{key}.{n}.buffer" );
		try
		{
			ClipData.Build( set, Buffer, frame0 =>
			{
				var pick = Rigs.PickForAnimation( frame0 );
				if ( pick.Rig is null )
					return null;

				rig = pick.Path;
				bones = pick.Rig.BoneNames.ToArray();
				throw new PickFound();
			} );
		}
		catch ( PickFound )
		{
		}
		catch ( Exception ex ) when ( ex is InvalidDataException or ArgumentException or NotSupportedException )
		{
		}

		return (rig, bones);
	}

	/// <summary>The rig and its bone names that AnimLoader gives the body model: the first decodable animation of the first <see cref="BodyAnimations"/> usable ones, its frame-0 pose.</summary>
	(string? Rig, string[] Bones) BodySkeleton( List<W2Animation> usable, string key )
	{
		byte[] Buffer( int n ) => _index.Read( $"{key}.{n}.buffer" );
		DecodedAnimation? first = null;
		foreach ( var animation in usable.Take( BodyAnimations ) )
		{
			try
			{
				first = animation.Decode( Buffer );
				break;
			}
			catch ( InvalidDataException ) { }
			catch ( ArgumentException ) { }
		}

		if ( first is null )
			return (null, Array.Empty<string>());

		var frame0 = Enumerable.Range( 0, first.BoneCount ).Select( b => first.Sample( b, 0 ) ).ToArray();
		var pick = Rigs.PickForAnimation( frame0 );
		return (pick.Path, pick.Rig is null ? Array.Empty<string>() : pick.Rig.BoneNames.ToArray());
	}

	sealed record RigBindCache( W2Rig Rig, System.Numerics.Matrix4x4[] ModelBind, Dictionary<string, int> BoneByName );

	readonly Dictionary<string, RigBindCache?> _rigCache = new( StringComparer.OrdinalIgnoreCase );

	RigBindCache? LoadRigCache( string rigPath )
	{
		var key = BundleIndex.NormalizePath( rigPath );
		if ( _rigCache.TryGetValue( key, out var known ) )
			return known;

		RigBindCache? cache = null;
		try
		{
			var bytes = _read( key );
			if ( bytes is not null )
			{
				var rig = W2Rig.Parse( bytes );
				var byName = new Dictionary<string, int>( StringComparer.OrdinalIgnoreCase );
				for ( var i = 0; i < rig.BoneNames.Count; i++ )
					byName.TryAdd( rig.BoneNames[i], i );
				cache = new RigBindCache( rig, rig.ModelBind(), byName );
			}
		}
		catch ( InvalidDataException ) { }

		return _rigCache[key] = cache;
	}

	/// <summary>
	/// Computes the RED model-space 12-float transform (metres, row-vector convention) for a <see cref="PartAttach.Bone"/> part by combining its local component offset
	/// (<see cref="CharacterPart.Matrix"/>) with the target bone's model-space bind pose from the character's <c>.w2rig</c>. Falls back to <see cref="CharacterPart.Matrix"/> when no rig or bone matches.
	/// </summary>
	public float[] ResolveBoneBindMatrix( CharacterAssembly assembly, CharacterPart part )
	{
		var target = !string.IsNullOrEmpty( part.BoneName ) ? part.BoneName : part.BoneSlot;
		if ( string.IsNullOrEmpty( target ) )
			return part.Matrix;

		RigBindCache? hit = null;
		int boneIndex = -1;
		if ( assembly.Primary is { RigExists: true } primary && LoadRigCache( primary.RigPath ) is { } primaryCache && primaryCache.BoneByName.TryGetValue( target, out boneIndex ) )
		{
			hit = primaryCache;
		}
		else
		{
			foreach ( var r in assembly.Rigs )
			{
				if ( !r.RigExists || r == assembly.Primary )
					continue;
				if ( LoadRigCache( r.RigPath ) is { } secCache && secCache.BoneByName.TryGetValue( target, out boneIndex ) )
				{
					hit = secCache;
					break;
				}
			}
		}

		if ( hit is null || boneIndex < 0 || boneIndex >= hit.ModelBind.Length )
			return part.Matrix;

		var b = hit.ModelBind[boneIndex];
		float[] boneMatrix =
		[
			b.M11, b.M12, b.M13,
			b.M21, b.M22, b.M23,
			b.M31, b.M32, b.M33,
			b.M41, b.M42, b.M43,
		];
		return RedTransform.Combine( part.Matrix, boneMatrix );
	}

	/// <summary>Bone names of the entity's primary rig in rig order; null when it has no readable primary rig. A body or clip set fits only with exactly these names.</summary>
	public string[]? PrimaryBoneNames( CharacterAssembly a )
	{
		if ( a.Primary is not { RigExists: true } primary )
			return null;

		if ( _rigBones.TryGetValue( primary.RigPath, out var known ) )
			return known;

		var names = LoadRigCache( primary.RigPath )?.Rig.BoneNames.ToArray();
		return _rigBones[primary.RigPath] = names;
	}

	static bool SameBones( string[]? a, string[]? b ) => a is { Length: > 0 } && b is not null && a.SequenceEqual( b );

	/// <summary>Short description of how two bone lists differ: names only in <paramref name="clip"/> (+) and only in <paramref name="rig"/> (-), first six of each.</summary>
	static string Difference( string[] clip, string[]? rig )
	{
		if ( rig is null )
			return "";

		var extra = clip.Except( rig ).ToList();
		var lacking = rig.Except( clip ).ToList();
		return $"; +{extra.Count} not on the rig ({string.Join( ",", extra.Take( 6 ) )}), -{lacking.Count} rig bones missing ({string.Join( ",", lacking.Take( 6 ) )})";
	}

	const int MaxDepth = 12;

	/// <summary>How many usable animations AnimLoader reads for the body skeleton (AnimLoader.MaxAnimations).</summary>
	const int BodyAnimations = 24;

	readonly BundleIndex _index;
	readonly Lazy<RigLibrary> _rigs;
	readonly Dictionary<string, string[]?> _rigBones = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>The rigs of the install, as the mount picks them (parsed once, on first use).</summary>
	RigLibrary Rigs => _rigs.Value;
	readonly Func<string, byte[]?> _read;
	readonly Lazy<GameDefs> _defs;
	readonly Lazy<Dictionary<string, string>> _itemEntities;
	readonly Dictionary<string, TemplateExtras> _extras = new( StringComparer.OrdinalIgnoreCase );

	public EntityLibrary Library { get; }

	/// <summary>Number of item entity stems that exist more than once in the install (the first path in index order is kept).</summary>
	public int DuplicateItemStems { get; private set; }

	public CharacterAssembler( BundleIndex index )
	{
		_index = index;
		_rigs = new Lazy<RigLibrary>( () => new RigLibrary( index ) );
		_read = path =>
		{
			var key = BundleIndex.NormalizePath( path );
			return index.TryGet( key, out var entry ) ? entry.Bundle.Read( entry ) : null;
		};
		Library = new EntityLibrary( _read );
		_defs = new Lazy<GameDefs>( () => GameDefs.Load( index ) );
		_itemEntities = new Lazy<Dictionary<string, string>>( () =>
		{
			var map = new Dictionary<string, string>( StringComparer.OrdinalIgnoreCase );
			foreach ( var path in index.Files.Keys )
			{
				if ( !path.EndsWith( ".w2ent", StringComparison.OrdinalIgnoreCase ) || !( path.StartsWith( "items/", StringComparison.OrdinalIgnoreCase ) || path.Contains( "/items/", StringComparison.OrdinalIgnoreCase ) ) )
					continue;

				var stem = path[( path.LastIndexOf( '/' ) + 1 )..^".w2ent".Length];
				if ( !map.TryAdd( stem, path ) )
					DuplicateItemStems++;
			}

			return map;
		} );
	}

	/// <summary>Template data that the entity reader does not decode: animation sets, behavior slots, equipment entries (of one file).</summary>
	sealed class TemplateExtras
	{
		public List<(string Name, string Component, List<string> Sets)> AnimSets { get; } = [];
		public List<CharacterBehavior> Behaviors { get; } = [];
		public List<(string Category, string Item)> Equipment { get; } = [];
	}

	TemplateExtras Extras( string path )
	{
		var key = BundleIndex.NormalizePath( path );
		if ( _extras.TryGetValue( key, out var known ) )
			return known;

		var extras = new TemplateExtras();
		_extras[key] = extras;
		var bytes = _read( key );
		if ( bytes is null || !Cr2wFile.IsCr2w( bytes ) )
			return extras;

		try
		{
			var file = Cr2wFile.Parse( bytes );
			foreach ( var chunk in file.Chunks )
			{
				switch ( chunk.TypeName )
				{
					case "CAnimAnimsetsParam":
					{
						var s = Cr2wReader.ReadChunk( file, chunk, out _ );
						var sets = new List<string>();
						foreach ( var h in s.Get<Cr2wArray>( "animationSets" )?.Items ?? [] )
							if ( HandlePath( file, h ) is { } p )
								sets.Add( BundleIndex.NormalizePath( p ) );

						extras.AnimSets.Add( ( s.Get<Cr2wScalar>( "name" )?.Text ?? "", s.Get<Cr2wScalar>( "componentName" )?.Text ?? "", sets ) );
						break;
					}

					case "CAnimatedComponent":
					case "CMovingAgentComponent":
					case "CMovingPhysicalAgentComponent":
					{
						var s = Cr2wReader.ReadChunk( file, chunk, out _ );
						var animSets = s.Get<Cr2wArray>( "animationSets" )?.Items;
						if ( animSets is { Count: > 0 } )
						{
							var sets = new List<string>();
							foreach ( var h in animSets )
								if ( HandlePath( file, h ) is { } p )
									sets.Add( BundleIndex.NormalizePath( p ) );
							if ( sets.Count > 0 )
								extras.AnimSets.Add( ( "", s.Get<Cr2wScalar>( "name" )?.Text ?? "", sets ) );
						}
						break;
					}

					case "CAnimBehaviorsParam":
					{
						var s = Cr2wReader.ReadChunk( file, chunk, out _ );
						var component = s.Get<Cr2wScalar>( "componentName" )?.Text ?? "";
						foreach ( var slot in s.Get<Cr2wArray>( "slots" )?.Items.OfType<Cr2wStruct>() ?? [] )
							extras.Behaviors.Add( new CharacterBehavior( component, slot.Get<Cr2wScalar>( "instanceName" )?.Text ?? "", HandlePath( file, slot.Get( "graph" ) ) ?? "" ) );
						break;
					}

					case "CEquipmentDefinitionEntry":
					{
						var s = Cr2wReader.ReadChunk( file, chunk, out _ );
						var item = s.Get<Cr2wScalar>( "defaultItemName" )?.Text ?? "";
						if ( item.Length > 0 )
							extras.Equipment.Add( ( s.Get<Cr2wScalar>( "category" )?.Text ?? "", item ) );
						break;
					}
				}
			}
		}
		catch ( Exception ex ) when ( ex is InvalidDataException or ArgumentOutOfRangeException or IndexOutOfRangeException )
		{
		}

		return extras;
	}

	static string? HandlePath( Cr2wFile file, Cr2wValue? v )
	{
		if ( v is not Cr2wScalar s )
			return null;
		if ( s.Text is { Length: > 0 } text )
			return text;
		return s.Integer < 0 && -s.Integer <= file.Imports.Count ? file.Imports[(int)( -s.Integer - 1 )].Path : null;
	}

	/// <summary>The template and the templates it includes, base first order is not needed here: the template itself comes first, then its includes depth first.</summary>
	IEnumerable<string> Chain( string path )
	{
		var seen = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		IEnumerable<string> Walk( string p, int depth )
		{
			var key = BundleIndex.NormalizePath( p );
			if ( depth > MaxDepth || !seen.Add( key ) || Library.Get( key ) is not { } t )
				yield break;

			yield return key;
			foreach ( var inc in t.Includes )
				foreach ( var x in Walk( inc, depth + 1 ) )
					yield return x;
		}

		return Walk( path, 0 );
	}

	static bool IsAgent( string type ) => type.Contains( "MovingAgent", StringComparison.Ordinal ) || type.Contains( "MovingPhysicalAgent", StringComparison.Ordinal );

	/// <summary>
	/// Assembles <paramref name="entityPath"/>. <paramref name="appearance"/> null or "*" takes the first appearance the template offers that adds components (some templates have an empty first one);
	/// a name picks that appearance. Returns null when the template does not load.
	/// </summary>
	public CharacterAssembly? Assemble( string entityPath, string? appearance = null )
	{
		try { return AssembleCore( entityPath, appearance ); }
		catch ( Exception ex ) when ( ex is InvalidDataException or OutOfMemoryException or ArgumentException or IndexOutOfRangeException or InvalidCastException or KeyNotFoundException )
		{
			// A template in the include chain is not an entity template or cannot be read: report it, do not throw.
			var broken = new CharacterAssembly { EntityPath = BundleIndex.NormalizePath( entityPath ), Unreadable = true };
			broken.Problems.Add( "unreadable template in the include chain: " + ex.GetType().Name + ": " + ex.Message );
			return broken;
		}
	}

	CharacterAssembly? AssembleCore( string entityPath, string? appearance )
	{
		var path = BundleIndex.NormalizePath( entityPath );
		if ( Library.Get( path ) is null )
			return null;

		var all = Library.AllAppearances( path );
		var chosen = ChooseAppearance( all, appearance );
		var assembly = new CharacterAssembly { EntityPath = path, Appearance = chosen?.Name ?? "", Appearances = all.Select( a => a.Name ).ToList() };
		var parts = Library.Resolve( path, chosen?.Name );

		// All entity slots across the include chain (first occurrence wins: the template overrides its includes).
		var allSlots = new Dictionary<string, EntitySlot>( StringComparer.OrdinalIgnoreCase );
		foreach ( var p in Chain( path ) )
			if ( Library.Get( p ) is { } t )
				foreach ( var sl in t.Slots )
					if ( sl.Name.Length > 0 )
						allSlots.TryAdd( sl.Name, sl );

		// The appearance's children attachments, from the CAppearanceComponent of the template chain: child component -> (attachment class, parent component, slot name, relative transform).
		var appearanceAttach = new Dictionary<string, (string Class, string Parent, string SlotName, RedTransform? Relative)>();
		if ( chosen is not null )
			foreach ( var p in Chain( path ) )
				if ( Library.Get( p ) is { } t )
					foreach ( var (name, list) in t.AppearanceAttachments )
						if ( name == chosen.Name )
							foreach ( var a in list )
							{
								var slotName = a.Attachment?.Get<Cr2wScalar>( "parentSlotName" )?.Text ?? "";
								RedTransform? rel = a.Attachment?.Get( "relativeTransform" ) is Cr2wStruct relStruct
									? RedTransform.Read( new Cr2wStruct( [new Cr2wField( "transform", "EngineTransform", relStruct )] ) )
									: null;
								appearanceAttach.TryAdd( a.ChildName, ( a.AttachmentClass, a.ParentName, slotName, rel ) );
							}

		// Collect skeletons first so MakePart can resolve bone names and CSkeletonBoneSlot bone indices against the primary rig.
		foreach ( var part in parts )
		{
			var c = part.Component;
			if ( c.Skeleton() is { } rigPath )
			{
				var exists = _index.TryGet( BundleIndex.NormalizePath( rigPath ), out _ );
				var hasParent = c.TransformParentChunk >= 0;
				assembly.Rigs.Add( new CharacterRig( c.Name, c.TypeName, BundleIndex.NormalizePath( rigPath ), exists, hasParent ) );
			}
		}

		// Primary skeleton: a movement agent (physics) names the entity's rig; otherwise the root animated component, otherwise the first one that names a rig.
		assembly.Primary = assembly.Rigs.FirstOrDefault( r => IsAgent( r.ComponentType ) ) ?? assembly.Rigs.FirstOrDefault( r => !r.HasParent ) ?? assembly.Rigs.FirstOrDefault();

		var primaryBones = PrimaryBoneNames( assembly );
		var primaryBoneSet = new HashSet<string>( primaryBones ?? [], StringComparer.OrdinalIgnoreCase );

		var collapsed = chosen is null ? new HashSet<string>() : new HashSet<string>( chosen.CollapsedComponents );
		foreach ( var part in parts )
		{
			if ( part.Mesh is null )
				continue;

			// Inferred (not run in the game): collapsed names only remove components of the base include chain; a component the
			// chosen appearance adds is kept (a peasant's head entity lists its own head components as collapsed, which dropped the head).
			if ( part.Appearance is null && collapsed.Contains( part.Component.Name ) )
			{
				assembly.CollapsedSkipped++;
				continue;
			}

			assembly.Parts.Add( MakePart( part, part.Appearance is null ? "entity" : "appearance:" + part.Appearance, appearanceAttach, allSlots, primaryBones, primaryBoneSet ) );
		}

		// Animation sets and behaviors from the template params of the chain; the params copied into an inheriting template ("wasIncluded") repeat the base ones, so entries are de-duplicated.
		var seenSets = new HashSet<string>();
		var seenBeh = new HashSet<string>();
		var equipment = new Dictionary<string, string>();
		foreach ( var p in Chain( path ) )
		{
			var extras = Extras( p );
			foreach ( var (name, component, sets) in extras.AnimSets )
				foreach ( var set in sets )
					if ( seenSets.Add( component + "|" + set ) )
						assembly.AnimSets.Add( new CharacterAnimSet( name, component, set, _index.TryGet( set, out _ ) ) );

			foreach ( var b in extras.Behaviors )
				if ( seenBeh.Add( b.Component + "|" + b.Instance + "|" + b.Graph ) )
					assembly.Behaviors.Add( b );

			// The template itself overrides what it includes: first occurrence of a category wins (the chain starts at the template).
			foreach ( var (category, item) in extras.Equipment )
				equipment.TryAdd( category, item );
		}

		// A named set is listed only when its clip file is built on the entity's own skeleton (the same bone names in the same order). The animator matches clips
		// to the body by name: woman_work.w2anims (93 bones, clips built on hinge_triss.w2rig) played on woman_base's 94-bone body drives 87 bones and leaves the rest at bind.
		var listed = new List<CharacterAnimSet>();
		foreach ( var set in assembly.AnimSets )
		{
			if ( !set.Exists )
			{
				listed.Add( set );
				continue;
			}

			var info = SetInfo( set.Path );
			if ( SameBones( info.ClipBones, primaryBones ) )
				listed.Add( set );
			else
				assembly.Problems.Add( $"{set.Path}: not listed, its clips are built on {info.ClipRig ?? "no rig"} ({info.ClipBones.Length} bones{Difference( info.ClipBones, primaryBones )})" );
		}

		assembly.AnimSets.Clear();
		assembly.AnimSets.AddRange( listed );

		foreach ( var (category, item) in equipment )
			AddItem( assembly, category, item, appearanceAttach, allSlots, primaryBones, primaryBoneSet );

		if ( assembly.Primary is null )
			assembly.Problems.Add( "no component names a skeleton" );
		else if ( !assembly.Primary.RigExists )
			assembly.Problems.Add( $"skeleton {assembly.Primary.RigPath} is not in the bundles" );

		return assembly;
	}

	static EntityAppearance? ChooseAppearance( List<EntityAppearance> all, string? name )
	{
		if ( all.Count == 0 )
			return null;
		if ( !string.IsNullOrEmpty( name ) && name != "*" )
			return all.FirstOrDefault( a => a.Name == name )
				?? all.FirstOrDefault( a => a.Name.Equals( name, StringComparison.OrdinalIgnoreCase ) );

		return all.FirstOrDefault( a => a.IncludedTemplates.Count > 0 ) ?? all[0];
	}

	CharacterPart MakePart(
		ResolvedPart part,
		string source,
		Dictionary<string, (string Class, string Parent, string SlotName, RedTransform? Relative)> appearanceAttach,
		Dictionary<string, EntitySlot> allSlots,
		string[]? primaryBones,
		HashSet<string> primaryBoneSet )
	{
		var c = part.Component;
		var attach = PartAttach.Free;
		var attachClass = "";
		var parent = "";
		var slot = "";
		var boneName = "";
		var matrix = part.Matrix;

		if ( Library.Get( part.TemplatePath ) is { } t && c.TransformParentChunk >= 0 )
		{
			var a = t.Attachments.FirstOrDefault( x => x.Streamed == c.Streamed && x.ChunkIndex == c.TransformParentChunk );
			if ( a is not null )
			{
				attachClass = a.TypeName;
				slot = a.ParentSlotName;
				parent = t.Components.FirstOrDefault( x => x.Streamed == c.Streamed && x.ChunkIndex == a.ParentChunk )?.Name ?? "";
				if ( a.TypeName is "CMeshSkinningAttachment" or "CAnimatedAttachment" )
				{
					attach = PartAttach.Skinned;
				}
				else if ( a.SlotType == "CSkeletonBoneSlot" )
				{
					attach = PartAttach.Bone;
					var es = slot.Length > 0 ? t.Slots.FirstOrDefault( s => s.Name == slot && s.BoneName.Length > 0 ) ?? ( allSlots.TryGetValue( slot, out var chainSlot ) && chainSlot.BoneName.Length > 0 ? chainSlot : null ) : null;
					if ( es is not null )
					{
						boneName = es.BoneName;
						if ( es.Transform != RedTransform.Identity )
							matrix = RedTransform.Combine( matrix, es.Transform.ToMatrix() );
					}
					else if ( slot.Length > 0 )
					{
						boneName = slot;
					}
					else if ( a.BoneIndex >= 0 && primaryBones is not null && a.BoneIndex < primaryBones.Length )
					{
						boneName = primaryBones[a.BoneIndex];
					}
				}
				else if ( slot.Length > 0 )
				{
					var es = t.Slots.FirstOrDefault( s => s.Name == slot && s.BoneName.Length > 0 )
						?? ( allSlots.TryGetValue( slot, out var chainSlot ) && chainSlot.BoneName.Length > 0 ? chainSlot : null );
					if ( es is not null )
					{
						attach = PartAttach.Bone;
						boneName = es.BoneName;
						if ( es.Transform != RedTransform.Identity )
							matrix = RedTransform.Combine( matrix, es.Transform.ToMatrix() );
					}
					else if ( a.TypeName == "CHardAttachment" && primaryBoneSet.Contains( slot ) )
					{
						attach = PartAttach.Bone;
						boneName = slot;
					}
				}
			}
		}

		if ( attach == PartAttach.Free && appearanceAttach.TryGetValue( c.Name, out var aa ) )
		{
			attachClass = aa.Class;
			parent = aa.Parent;
			if ( aa.Class is "CMeshSkinningAttachment" or "CAnimatedAttachment" )
			{
				attach = PartAttach.Skinned;
			}
			else if ( aa.Class == "CHardAttachment" && aa.SlotName.Length > 0 )
			{
				slot = aa.SlotName;
				if ( aa.Relative is { } rel )
					matrix = RedTransform.Combine( matrix, rel.ToMatrix() );
				if ( allSlots.TryGetValue( slot, out var es ) && es.BoneName.Length > 0 )
				{
					attach = PartAttach.Bone;
					boneName = es.BoneName;
					if ( es.Transform != RedTransform.Identity )
						matrix = RedTransform.Combine( matrix, es.Transform.ToMatrix() );
				}
				else if ( primaryBoneSet.Contains( slot ) )
				{
					attach = PartAttach.Bone;
					boneName = slot;
				}
			}
		}

		var mesh = BundleIndex.NormalizePath( part.Mesh! );
		var visible = c.DrawableFlags.Count == 0 || c.DrawableFlags.Contains( "DF_IsVisible" );
		return new CharacterPart( c.Name, source, mesh, part.TemplatePath, attach, attachClass, parent, slot, matrix, _index.TryGet( mesh, out _ ), visible, boneName );
	}

	void AddItem(
		CharacterAssembly assembly,
		string category,
		string item,
		Dictionary<string, (string Class, string Parent, string SlotName, RedTransform? Relative)> appearanceAttach,
		Dictionary<string, EntitySlot> allSlots,
		string[]? primaryBones,
		HashSet<string> primaryBoneSet )
	{
		var def = _defs.Value.Item( item );
		var template = def?.EquipTemplate;
		string? entity = null;
		if ( def is null )
			assembly.Problems.Add( $"item '{item}' ({category}) is not in the item tables" );
		else if ( string.IsNullOrEmpty( template ) )
			assembly.Problems.Add( $"item '{item}' has no equip_template" );
		else if ( !_itemEntities.Value.TryGetValue( template, out entity ) )
			assembly.Problems.Add( $"item '{item}': template '{template}' is not an entity in the bundles" );

		assembly.Items.Add( new CharacterItem( category, item, template, entity ) );
		if ( entity is null )
			return;

		foreach ( var part in Library.Resolve( entity ) )
			if ( part.Mesh is not null )
				assembly.Parts.Add( MakePart( part, "item:" + item, appearanceAttach, allSlots, primaryBones, primaryBoneSet ) );
	}
}

static class EntityComponentExtensions
{
	/// <summary>Depot path of the component's <c>skeleton</c> handle, null when it has none.</summary>
	public static string? Skeleton( this EntityComponent c ) => c.Resources.FirstOrDefault( r => r.Property == "skeleton" )?.Path;
}
