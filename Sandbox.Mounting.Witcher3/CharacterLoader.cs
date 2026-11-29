using Tw3.Archive;
using Tw3.Formats;

namespace Sandbox.Mounting.Witcher3;

/// <summary>
/// Character and vehicle prefabs (see docs\CHARACTERS.md): <c>mount://witcher3/characters/&lt;entity path without .w2ent&gt;.prefab</c>
/// (and <c>.../&lt;entity path&gt;/&lt;appearance&gt;.prefab</c> or <c>.../@&lt;appearance&gt;.prefab</c> via <see cref="ResourceLoader.ResolveChild"/>, plus <c>.../appearances.txt</c>).
/// The prefab root is "tw3_character"; its children are
///   "body": a SkinnedModelRenderer on the entity's animation model (the skeleton of the entity's own rig, built by AnimLoader from the highest-ranked animation set that fits the rig),
///   one child per visible mesh part:
///     - skinned parts: SkinnedModelRenderer whose BoneMergeTarget is the body renderer,
///     - static free parts (e.g. boat hull/deck/panels): ModelRenderer at the part's entity-space transform,
///     - bone-attached parts (<see cref="PartAttach.Bone"/>): ModelRenderer named <c>bone:&lt;BoneName&gt;:&lt;PartName&gt;</c> at the target bone's model-space bind transform combined with the part's local offset,
///   "anim|&lt;path&gt;" children: one per animation set the entity names whose clips are built on the entity's own rig (same bone names; other sets are left out and named in info|problem) (the name is the mount path of the set's model: Model.Load( "mount://witcher3/&lt;path&gt;.vmdl" )),
///   "info|..." children: rig path, appearance, problems.
/// Built when first loaded; engine objects are created on the main thread inside Load.
/// </summary>
static class CharacterService
{
	static readonly Sandbox.Diagnostics.Logger Log = new( "witcher3" );
	static CharacterAssembler? _assembler;
	static BundleIndex? _for;

	public static CharacterAssembler Assembler( BundleIndex index )
	{
		if ( _assembler is null || !ReferenceEquals( _for, index ) )
		{
			_assembler = new CharacterAssembler( index );
			_for = index;
		}

		return _assembler;
	}

	const string PrefabExtension = ".prefab";

	public static void Register( MountContext context, BundleIndex index )
	{
		var n = 0;
		foreach ( var path in index.Files.Keys )
		{
			if ( !path.EndsWith( ".w2ent", StringComparison.OrdinalIgnoreCase ) )
				continue;

			var key = "characters/" + path[..^".w2ent".Length];
			context.Add( ResourceType.PrefabFile, key, new CharacterPrefabLoader( path ) { Flags = ResourceFlags.DeveloperOnly } );
			context.Add( ResourceType.Text, key, new CharacterVariantsLoader( path ) { Flags = ResourceFlags.DeveloperOnly } );
			n++;
		}

		Log.Info( $"Registered {n} character prefabs (characters/<entity path>)" );
	}

	internal static ResourceLoader? ResolveAppearanceChild( Witcher3Mount host, string entityPath, string name, out ResourceType type )
	{
		type = ResourceType.PrefabFile;

		if ( string.IsNullOrEmpty( name ) || name.Contains( '/' ) )
			return null;

		if ( name.Equals( "appearances.txt", StringComparison.OrdinalIgnoreCase ) || name.Equals( "appearances", StringComparison.OrdinalIgnoreCase ) )
		{
			type = ResourceType.Text;
			return new CharacterAppearancesTextLoader( entityPath );
		}

		var stem = name.EndsWith( PrefabExtension, StringComparison.OrdinalIgnoreCase )
			? name[..^PrefabExtension.Length]
			: name;

		if ( string.IsNullOrWhiteSpace( stem ) )
			return null;

		try
		{
			var assembler = Assembler( host.Index );
			var all = assembler.Library.AllAppearances( entityPath );
			if ( all.Count == 0 )
				return null;

			var matched = all.FirstOrDefault( a => a.Name.Equals( stem, StringComparison.OrdinalIgnoreCase ) );
			if ( matched is null && stem.StartsWith( '@' ) && stem.Length > 1 )
			{
				var stripped = stem[1..];
				matched = all.FirstOrDefault( a => a.Name.Equals( stripped, StringComparison.OrdinalIgnoreCase ) );
			}

			return matched is not null ? new CharacterPrefabLoader( entityPath, matched.Name ) : null;
		}
		catch ( Exception ex )
		{
			Log.Warning( $"character {entityPath}: failed to resolve appearance child '{name}': {ex.Message}" );
			return null;
		}
	}

	/// <summary>Console command that tests loading Roach (horse), Geralt's boat, a bone-attached character, and a named <c>@appearance</c> child prefab via <see cref="ResourceLoader.ResolveChild"/>.</summary>
	[ConCmd( "witcher3_vehicles_test", Help = "Test loading Roach, Boat, bone-attached character, and @appearance child prefabs." )]
	public static void VehiclesTestCommand()
	{
		var cases = new (string Label, string Path)[]
		{
			( "Roach (horse)", "mount://witcher3/characters/characters/npc_entities/animals/horse/player_horse.prefab" ),
			( "Boat (gameplay_boat_base)", "mount://witcher3/characters/environment/decorations/ships/basic/geralt_boat/gameplay_boat/gameplay_boat_base.prefab" ),
			( "Bone-attached (Wild Hunt)", "mount://witcher3/characters/quests/part_2/quest_files/q403_battle/entities/q403_wild_hunt_soldier_background.prefab" ),
			( "Roach @appearance (ResolveChild)", "mount://witcher3/characters/characters/npc_entities/animals/horse/player_horse/@player_horse_fire_armor_saddle_and_blinders.prefab" ),
		};

		var passed = 0;
		foreach ( var (label, path) in cases )
		{
			try
			{
				var prefab = PrefabFile.Load( path );
				if ( prefab is null || !prefab.IsValid() )
				{
					Log.Warning( $"[witcher3_vehicles_test] FAIL {label}: {path} returned null/invalid" );
					continue;
				}

				var scene = SceneUtility.GetPrefabScene( prefab );
				var children = scene?.Children ?? [];
				var skinned = 0;
				var staticRenderers = 0;
				var boneAttach = 0;
				var infoParts = "";
				var infoAppearance = "";
				var hasBody = false;

				foreach ( var child in children )
				{
					if ( child.Name == "body" )
					{
						hasBody = true;
						continue;
					}
					if ( child.Name.StartsWith( "info|parts|", StringComparison.Ordinal ) )
					{
						infoParts = child.Name["info|parts|".Length..];
						continue;
					}
					if ( child.Name.StartsWith( "info|appearance|", StringComparison.Ordinal ) )
					{
						infoAppearance = child.Name["info|appearance|".Length..];
						continue;
					}
					if ( child.Name.StartsWith( "bone:", StringComparison.Ordinal ) )
						boneAttach++;

					if ( child.Components.Get<SkinnedModelRenderer>() is not null )
						skinned++;
					else if ( child.Components.Get<ModelRenderer>() is not null )
						staticRenderers++;
				}

				var totalRenderers = skinned + staticRenderers;
				Log.Info( $"[witcher3_vehicles_test] OK {label}: appearance='{infoAppearance}', body={hasBody}, renderers={totalRenderers} (skinned={skinned}, static={staticRenderers}, bone={boneAttach}), parts=[{infoParts}] ({path})" );
				if ( totalRenderers > 0 )
					passed++;
			}
			catch ( Exception ex )
			{
				Log.Warning( $"[witcher3_vehicles_test] FAIL {label}: {path}: {ex.Message}" );
			}
		}

		Log.Info( $"[witcher3_vehicles_test] Summary: {passed}/{cases.Length} passed" );
	}
}

class CharacterPrefabLoader( string entityPath, string? appearance = null ) : ResourceLoader<Witcher3Mount>
{
	PrefabFile? _prefab;

	protected override ResourceLoader? ResolveChild( string name, out ResourceType type )
	{
		// Only the base template loader resolves appearance children.
		if ( appearance is not null )
		{
			type = ResourceType.PrefabFile;
			return null;
		}

		return CharacterService.ResolveAppearanceChild( Host, entityPath, name, out type );
	}

	protected override object Load()
	{
		Witcher3Mount.Trace( "character", Path );
		var assembler = CharacterService.Assembler( Host.Index );
		var assembly = assembler.Assemble( entityPath, appearance ) ?? throw new NotSupportedException( $"{entityPath}: template does not load" );

		// Body: the animation model of the best listed set whose body skeleton has the rig's bone names in order (ranked by locomotion-like sequence names, see CharacterAssembler.BodySetCandidates).
		Model? bodyModel = null;
		string bodySet = "";
		int bodyLocomotion = 0;
		var rigBones = assembler.PrimaryBoneNames( assembly )?.Length ?? 0;
		foreach ( var set in assembler.BodySetCandidates( assembly ).Take( 6 ) )
		{
			try
			{
				var loaded = Model.Load( $"mount://witcher3/{set.Path}.vmdl" );
				if ( loaded is not null && loaded.IsValid() && !loaded.IsError )
				{
					bodyModel = loaded;
					bodySet = set.Path;
					bodyLocomotion = assembler.LocomotionSequences( set.Path );
					break;
				}
			}
			catch ( Exception ex )
			{
				Log.Warning( $"character {entityPath}: {set.Path}: {ex.Message}" );
			}
		}

		var builder = new PrefabBuilder().WithName( Path );
		int merged = 0, staticParts = 0, boneAttached = 0, failed = 0;
		using ( builder.Scope() )
		{
			var root = new GameObject( true, "tw3_character" );
			SkinnedModelRenderer? body = null;
			if ( bodyModel is not null )
			{
				var bodyObject = new GameObject( root, true, "body" );
				body = bodyObject.Components.Create<SkinnedModelRenderer>();
				body.Model = bodyModel;
				body.UseAnimGraph = false;
			}

			foreach ( var part in assembly.Parts.Where( p => p.Visible && p.MeshExists ) )
			{
				Model? model = null;
				try
				{
					var loaded = Model.Load( $"mount://witcher3/{part.Mesh}.vmdl" );
					if ( loaded is not null && loaded.IsValid() && !loaded.IsError )
						model = loaded;
				}
				catch ( Exception ex )
				{
					Log.Warning( $"character {entityPath}: {part.Mesh}: {ex.Message}" );
				}

				if ( model is null ) { failed++; continue; }

				var partName = part.Name.Length > 0 ? part.Name : part.Mesh;

				if ( part.Attach == PartAttach.Bone )
				{
					var boneName = !string.IsNullOrEmpty( part.BoneName ) ? part.BoneName : part.BoneSlot;
					var bindMatrix = assembler.ResolveBoneBindMatrix( assembly, part );
					var transform = WorldPlacement.ToEngine( bindMatrix, out _, out _ );
					var goName = boneName.Length > 0 ? $"bone:{boneName}:{partName}" : partName;
					var go = new GameObject( root, true, goName );
					go.LocalTransform = transform;
					var renderer = go.Components.Create<ModelRenderer>();
					renderer.Model = model;
					boneAttached++;
					continue;
				}

				if ( part.Attach == PartAttach.Free && model.BoneCount == 0 )
				{
					var go = new GameObject( root, true, partName );
					go.LocalTransform = WorldPlacement.ToEngine( part.Matrix, out _, out _ );
					var renderer = go.Components.Create<ModelRenderer>();
					renderer.Model = model;
					staticParts++;
					continue;
				}

				{
					var go = new GameObject( root, true, partName );
					if ( body is null && part.Attach == PartAttach.Free )
						go.LocalTransform = WorldPlacement.ToEngine( part.Matrix, out _, out _ );
					var renderer = go.Components.Create<SkinnedModelRenderer>();
					renderer.Model = model;
					renderer.UseAnimGraph = false;
					if ( body is not null )
						renderer.BoneMergeTarget = body;
					merged++;
				}
			}

			foreach ( var set in assembly.AnimSets.Where( s => s.Exists ) )
				_ = new GameObject( root, true, $"anim|{set.Component}|{set.Path}" );

			var totalBuilt = merged + staticParts + boneAttached;
			_ = new GameObject( root, true, $"info|rig|{assembly.Primary?.RigPath ?? ""}|{rigBones}" );
			_ = new GameObject( root, true, $"info|appearance|{assembly.Appearance}" );
			_ = new GameObject( root, true, $"info|bodyset|{bodySet}" );
			_ = new GameObject( root, true, $"info|parts|{totalBuilt} built ({merged} skinned, {staticParts} static, {boneAttached} bone), {failed} failed" );
			foreach ( var problem in assembly.Problems )
				_ = new GameObject( root, true, $"info|problem|{problem}" );
		}

		Log.Info( $"character {entityPath}{(appearance is not null ? $"@{appearance}" : "")}: rig {assembly.Primary?.RigPath}, body {(bodyModel is null ? "none" : $"{bodySet} ({bodyLocomotion} locomotion sequences)")}, {merged} skinned, {staticParts} static, {boneAttached} bone, {failed} failed, {assembly.AnimSets.Count} animation sets" );
		return _prefab = builder.Create() ?? throw new InvalidOperationException( $"{Path}: could not create the character prefab" );
	}

	protected override void Shutdown()
	{
		PrefabBuilder.Destroy( _prefab );
		_prefab = null;
		base.Shutdown();
	}
}

/// <summary>
/// Lightweight <see cref="ResourceType.Text"/> parent registered at <c>characters/&lt;entity path without .w2ent&gt;</c>
/// (without the <c>.prefab</c> suffix that <see cref="ResourceType.PrefabFile"/> appends), so
/// <c>BaseGameMount.GetByPath</c> resolves <c>characters/&lt;entity&gt;/&lt;appearance&gt;.prefab</c>,
/// <c>characters/&lt;entity&gt;/@&lt;appearance&gt;.prefab</c>, and <c>characters/&lt;entity&gt;/appearances.txt</c>.
/// </summary>
sealed class CharacterVariantsLoader( string entityPath ) : ResourceLoader<Witcher3Mount>
{
	protected override ResourceLoader? ResolveChild( string name, out ResourceType type )
		=> CharacterService.ResolveAppearanceChild( Host, entityPath, name, out type );

	protected override object Load()
	{
		Witcher3Mount.Trace( "character_appearances", Path );
		var assembler = CharacterService.Assembler( Host.Index );
		var all = assembler.Library.AllAppearances( entityPath );
		return all.Count == 0 ? "" : string.Join( "\n", all.Select( a => a.Name ) );
	}
}

sealed class CharacterAppearancesTextLoader( string entityPath ) : ResourceLoader<Witcher3Mount>
{
	protected override object Load()
	{
		Witcher3Mount.Trace( "character_appearances", Path );
		var assembler = CharacterService.Assembler( Host.Index );
		var all = assembler.Library.AllAppearances( entityPath );
		return all.Count == 0 ? "" : string.Join( "\n", all.Select( a => a.Name ) );
	}
}
