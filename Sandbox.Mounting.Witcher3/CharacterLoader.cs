using Tw3.Archive;
using Tw3.Formats;

namespace Sandbox.Mounting.Witcher3;

/// <summary>
/// Character prefabs (see docs\CHARACTERS.md): <c>mount://witcher3/characters/&lt;entity path without .w2ent&gt;.prefab</c> (and <c>.../&lt;path&gt;@&lt;appearance&gt;</c> for a named appearance).
/// The prefab root is "tw3_character"; its children are
///   "body": a SkinnedModelRenderer on the entity's animation model (the skeleton of the entity's own rig, built by AnimLoader from the highest-ranked animation set that fits the rig),
///   one child per visible mesh part with a SkinnedModelRenderer whose BoneMergeTarget is the body renderer,
///   "anim|&lt;path&gt;" children: one per animation set the entity names whose clips are built on the entity's own rig (same bone names; other sets are left out and named in info|problem) (the name is the mount path of the set's model: Model.Load( "mount://witcher3/&lt;path&gt;.vmdl" )),
///   "info|..." children: rig path, appearance, problems.
/// Built when first loaded; engine objects are created on the main thread inside Load.
/// </summary>
static class CharacterService
{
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

	public static void Register( MountContext context, BundleIndex index )
	{
		var n = 0;
		foreach ( var path in index.Files.Keys )
		{
			if ( !path.EndsWith( ".w2ent", StringComparison.OrdinalIgnoreCase ) )
				continue;

			context.Add( ResourceType.PrefabFile, "characters/" + path[..^".w2ent".Length], new CharacterPrefabLoader( path ) { Flags = ResourceFlags.DeveloperOnly } );
			n++;
		}

		new Sandbox.Diagnostics.Logger( "witcher3" ).Info( $"Registered {n} character prefabs (characters/<entity path>)" );
	}
}

class CharacterPrefabLoader( string entityPath ) : ResourceLoader<Witcher3Mount>
{
	PrefabFile? _prefab;

	protected override object Load()
	{
		Witcher3Mount.Trace( "character", Path );
		var assembler = CharacterService.Assembler( Host.Index );
		var assembly = assembler.Assemble( entityPath, null ) ?? throw new NotSupportedException( $"{entityPath}: template does not load" );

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
		int merged = 0, failed = 0;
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
				if ( part.Attach == PartAttach.Bone )
					continue;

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

				var go = new GameObject( root, true, part.Name.Length > 0 ? part.Name : part.Mesh );
				var renderer = go.Components.Create<SkinnedModelRenderer>();
				renderer.Model = model;
				renderer.UseAnimGraph = false;
				if ( body is not null )
					renderer.BoneMergeTarget = body;
				merged++;
			}

			foreach ( var set in assembly.AnimSets.Where( s => s.Exists ) )
				_ = new GameObject( root, true, $"anim|{set.Component}|{set.Path}" );

			_ = new GameObject( root, true, $"info|rig|{assembly.Primary?.RigPath ?? ""}|{rigBones}" );
			_ = new GameObject( root, true, $"info|appearance|{assembly.Appearance}" );
			_ = new GameObject( root, true, $"info|bodyset|{bodySet}" );
			_ = new GameObject( root, true, $"info|parts|{merged} built, {failed} failed" );
			foreach ( var problem in assembly.Problems )
				_ = new GameObject( root, true, $"info|problem|{problem}" );
		}

		Log.Info( $"character {entityPath}: rig {assembly.Primary?.RigPath}, body {(bodyModel is null ? "none" : $"{bodySet} ({bodyLocomotion} locomotion sequences)")}, {merged} parts, {failed} failed, {assembly.AnimSets.Count} animation sets" );
		return _prefab = builder.Create() ?? throw new InvalidOperationException( $"{Path}: could not create the character prefab" );
	}

	protected override void Shutdown()
	{
		PrefabBuilder.Destroy( _prefab );
		_prefab = null;
		base.Shutdown();
	}
}
