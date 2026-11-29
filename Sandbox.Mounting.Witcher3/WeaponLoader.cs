using System.Globalization;
using System.Text;
using Tw3.Archive;
using Tw3.CR2W;
using Tw3.Formats;

namespace Sandbox.Mounting.Witcher3;

/// <summary>
/// Registers The Witcher 3's weapons and related combat items natively through s&amp;box's Mount Prefab / Weapon system
/// (<see cref="ResourceType.PrefabFile"/> + <see cref="PrefabBuilder"/> + <see cref="BaseCombatWeapon"/>).
/// <para>
/// Weapons are registered at <c>mount://witcher3/entities/weapons/&lt;group&gt;/&lt;slug&gt;.prefab</c> with the <c>"weapon"</c> tag
/// (picked up automatically by Sandbox's Weapons spawn menu tab and NPC weapon picker via <c>MountedPrefabs.WeaponTag</c>).
/// Related combat items (crossbow bolts, shields) are registered at <c>mount://witcher3/entities/items/&lt;group&gt;/&lt;slug&gt;.prefab</c>
/// with the <c>"item"</c> tag (picked up by Sandbox's Entities spawn menu tab via <c>MountedPrefabs.ItemTag</c>).
/// </para>
/// <para>
/// Registration reads only item XML definitions and the bundle TOC (no <c>.w2ent</c> or <c>.w2mesh</c> payloads).
/// Each prefab resolves its entity template, mesh, world/view model parts, and stats lazily on first load.
/// </para>
/// </summary>
static class WeaponLoader
{
	static readonly Sandbox.Diagnostics.Logger Log = new( "witcher3" );
	static readonly object StateLock = new();

	const string WeaponTag = "weapon";
	const string ItemTag = "item";

	static Witcher3Mount? _mount;
	static List<WeaponEntry> _weapons = [];
	static List<WeaponEntry> _combatItems = [];
	static Dictionary<string, int> _countsByGroup = new( StringComparer.OrdinalIgnoreCase );
	static string? _fallbackBombMesh;
	static bool _fallbackBombMeshSearched;

	/// <summary>Weapon gameplay archetype determining hold type, slot, ammo rules, and attack behaviour.</summary>
	internal enum WeaponArchetype
	{
		SteelSword,
		SilverSword,
		MeleeOneHanded,
		MeleeTwoHanded,
		Crossbow,
		Bow,
		Bomb,
		Torch,
		Bolt,
		Shield,
	}

	/// <summary>Lightweight registration record kept in memory; meshes are resolved lazily on first load.</summary>
	internal sealed class WeaponEntry
	{
		public required string ItemName { get; init; }
		public required string DisplayName { get; init; }
		public required string Category { get; init; }
		public required string Group { get; init; }
		public required string Slug { get; init; }
		public required string PrefabRelativePath { get; init; }
		public required string WorldModelRelativePath { get; init; }
		public required string ViewModelRelativePath { get; init; }
		public required string EntityPath { get; init; }
		public required WeaponArchetype Archetype { get; init; }
		public required bool IsWeapon { get; init; }
		public required float SlashingDamage { get; init; }
		public required float SilverDamage { get; init; }
		public required float PiercingDamage { get; init; }
		public required float BludgeoningDamage { get; init; }
		public required float FireDamage { get; init; }
		public required float FrostDamage { get; init; }
		public required float ElementalDamage { get; init; }
		public required float PhysicalDamage { get; init; }
		public required float ArmorReduction { get; init; }
		public required float Weight { get; init; }
		public required int Price { get; init; }
		public required int AmmoCount { get; init; }
		public required string Description { get; init; }

		/// <summary>Primary resolved depot <c>.w2mesh</c> path, cached on first load.</summary>
		public string? ResolvedMeshPath { get; set; }
		public bool MeshResolved { get; set; }
	}

	/// <summary>
	/// Discovers Witcher 3 weapons and related combat items from item XML definitions + <see cref="BundleIndex"/>
	/// and registers lazy <see cref="ResourceType.PrefabFile"/> loaders on <paramref name="context"/>.
	/// </summary>
	public static void Register( MountContext context, Witcher3Mount mount )
	{
		var index = mount.Index;
		var entityByStem = BuildItemEntityStemMap( index );
		var defs = LoadItemDefs( index );

		var weapons = new List<WeaponEntry>();
		var combatItems = new List<WeaponEntry>();
		var counts = new Dictionary<string, int>( StringComparer.OrdinalIgnoreCase );
		var usedPaths = new HashSet<string>( StringComparer.OrdinalIgnoreCase );

		// Iterate deduplicated canonical item definitions (later DLC definitions win via GameDefs.Item).
		var seenNames = new HashSet<string>( StringComparer.Ordinal );
		foreach ( var raw in defs.Items )
		{
			if ( string.IsNullOrWhiteSpace( raw.Name ) || !seenNames.Add( raw.Name ) )
				continue;

			var item = defs.Item( raw.Name ) ?? raw;
			if ( !TryClassify( item, out var archetype, out var group, out var isWeapon ) )
				continue;

			var entityPath = ResolveEntityPath( item, index, entityByStem );
			if ( entityPath is null )
				continue;

			var baseSlug = SanitizeSlug( item.Name );
			if ( string.IsNullOrEmpty( baseSlug ) )
				continue;

			var folder = isWeapon ? $"entities/weapons/{group}" : $"entities/items/{group}";
			var slug = MakeUniqueSlug( folder, baseSlug, usedPaths );

			var stats = defs.ResolveItem( item.Name );
			var slashing = StatValue( stats, "SlashingDamage" );
			var silver = StatValue( stats, "SilverDamage" );
			var piercing = StatValue( stats, "PiercingDamage" );
			var bludgeoning = StatValue( stats, "BludgeoningDamage" );
			var fire = StatValue( stats, "FireDamage" );
			var frost = StatValue( stats, "FrostDamage" );
			var elemental = StatValue( stats, "ElementalDamage" );
			var physical = StatValue( stats, "PhysicalDamage" );
			var armorRed = StatValue( stats, "armor_reduction" );
			var weight = (float)( defs.ItemWeight( item.Name ) ?? 1.0 );
			var price = (int)Math.Round( item.Price ?? 0 );
			var ammo = Math.Max( 1, (int)Math.Round( StatValue( stats, "ammo" ) ) );

			var displayName = FormatDisplayName( item.Name );
			var description = BuildDescription( archetype, item.Category, slashing, silver, piercing, bludgeoning, fire, physical, weight );

			var entry = new WeaponEntry
			{
				ItemName = item.Name,
				DisplayName = displayName,
				Category = item.Category,
				Group = group,
				Slug = slug,
				PrefabRelativePath = $"{folder}/{slug}.prefab",
				WorldModelRelativePath = $"entities/parts/weapons/{group}/{slug}_wm.prefab",
				ViewModelRelativePath = $"entities/parts/weapons/{group}/{slug}_vm.prefab",
				EntityPath = entityPath,
				Archetype = archetype,
				IsWeapon = isWeapon,
				SlashingDamage = slashing,
				SilverDamage = silver,
				PiercingDamage = piercing,
				BludgeoningDamage = bludgeoning,
				FireDamage = fire,
				FrostDamage = frost,
				ElementalDamage = elemental,
				PhysicalDamage = physical,
				ArmorReduction = armorRed,
				Weight = weight,
				Price = price,
				AmmoCount = ammo,
				Description = description,
			};

			if ( isWeapon )
			{
				var wmLoader = new WeaponPartPrefabLoader( entry, isViewModel: false ) { Flags = ResourceFlags.DeveloperOnly };
				var vmLoader = new WeaponPartPrefabLoader( entry, isViewModel: true ) { Flags = ResourceFlags.DeveloperOnly };
				context.Add( ResourceType.PrefabFile, entry.WorldModelRelativePath, wmLoader );
				context.Add( ResourceType.PrefabFile, entry.ViewModelRelativePath, vmLoader );

				var weaponLoader = new WeaponPrefabLoader( entry );
				weaponLoader.Tags.Add( WeaponTag );
				context.Add( ResourceType.PrefabFile, entry.PrefabRelativePath, weaponLoader );

				weapons.Add( entry );
			}
			else
			{
				var itemLoader = new CombatItemPrefabLoader( entry );
				itemLoader.Tags.Add( ItemTag );
				context.Add( ResourceType.PrefabFile, entry.PrefabRelativePath, itemLoader );

				combatItems.Add( entry );
			}

			counts[group] = counts.GetValueOrDefault( group ) + 1;
		}

		lock ( StateLock )
		{
			_mount = mount;
			_weapons = weapons;
			_combatItems = combatItems;
			_countsByGroup = counts;
		}

		context.Add( ResourceType.Text, "data/weapons/index.json", new DataJsonLoader( BuildIndexJson ) );

		var breakdown = string.Join( ", ", counts.OrderBy( kv => kv.Key, StringComparer.Ordinal ).Select( kv => $"{kv.Key}={kv.Value}" ) );
		Log.Info( $"Registered {weapons.Count} mount weapons (tag '{WeaponTag}') and {combatItems.Count} combat items (tag '{ItemTag}'): {breakdown}" );
	}

	/// <summary>Clears static weapon registration state on mount shutdown.</summary>
	public static void Shutdown()
	{
		lock ( StateLock )
		{
			_mount = null;
			_weapons = [];
			_combatItems = [];
			_countsByGroup = new( StringComparer.OrdinalIgnoreCase );
			_fallbackBombMesh = null;
			_fallbackBombMeshSearched = false;
		}
	}

	/// <summary>Total registered mount weapons (prefabs tagged <c>"weapon"</c>).</summary>
	public static int WeaponCount
	{
		get { lock ( StateLock ) return _weapons.Count; }
	}

	/// <summary>Total registered combat items (prefabs tagged <c>"item"</c>).</summary>
	public static int CombatItemCount
	{
		get { lock ( StateLock ) return _combatItems.Count; }
	}

	/// <summary>Resolves and caches the primary <c>.w2mesh</c> depot path for an entry's <c>.w2ent</c> template.</summary>
	internal static string? ResolvePrimaryMesh( Witcher3Mount mount, WeaponEntry entry )
	{
		if ( entry.MeshResolved )
			return entry.ResolvedMeshPath;

		string? found = null;
		try
		{
			var library = CharacterService.Assembler( mount.Index ).Library;
			found = PickVisibleMesh( mount.Index, library, entry.EntityPath );

			// Some templates (notably W3Petard bombs such as petard_grapeshot.w2ent) delegate visuals
			// to a nested CEntityTemplate (e.g. items/weapons/projectiles/petards/model/petard_body1.w2ent)
			// or import a CMesh directly. Walk nested template imports up to depth 3.
			if ( found is null )
			{
				var visited = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
				found = ResolveMeshFromTemplateImports( mount.Index, library, entry.EntityPath, visited, depth: 0 );
			}

			// Final fallback for bombs/petards whose template has no resolvable mesh import.
			if ( found is null && entry.Archetype == WeaponArchetype.Bomb )
				found = GetFallbackBombMesh( mount.Index );
		}
		catch ( Exception ex )
		{
			Log.Warning( $"weapon '{entry.ItemName}' ({entry.EntityPath}): failed to resolve mesh: {ex.Message}" );
		}

		entry.ResolvedMeshPath = found;
		entry.MeshResolved = true;
		return found;
	}

	static string? PickVisibleMesh( BundleIndex index, EntityLibrary library, string entityPath )
	{
		string? fallback = null;
		foreach ( var part in library.Resolve( entityPath ) )
		{
			if ( string.IsNullOrEmpty( part.Mesh ) )
				continue;

			var norm = BundleIndex.NormalizePath( part.Mesh );
			if ( !index.TryGet( norm, out _ ) )
				continue;

			var visible = part.Component.DrawableFlags.Count == 0 || part.Component.DrawableFlags.Contains( "DF_IsVisible" );
			if ( visible )
				return norm;

			fallback ??= norm;
		}
		return fallback;
	}

	static string? ResolveMeshFromTemplateImports(
		BundleIndex index,
		EntityLibrary library,
		string entityPath,
		HashSet<string> visited,
		int depth )
	{
		if ( depth > 3 || !visited.Add( entityPath ) || !index.TryGet( entityPath, out _ ) )
			return null;

		var cr2w = Cr2wFile.Parse( index.Read( entityPath ) );
		string? fxMeshFallback = null;
		var childTemplates = new List<string>();

		foreach ( var imp in cr2w.Imports )
		{
			if ( string.IsNullOrEmpty( imp.Path ) )
				continue;

			var norm = BundleIndex.NormalizePath( imp.Path );
			if ( !index.TryGet( norm, out _ ) )
				continue;

			if ( norm.EndsWith( ".w2mesh", StringComparison.OrdinalIgnoreCase ) )
			{
				if ( !norm.StartsWith( "fx/", StringComparison.OrdinalIgnoreCase ) )
					return norm;
				fxMeshFallback ??= norm;
			}
			else if ( norm.EndsWith( ".w2ent", StringComparison.OrdinalIgnoreCase ) )
			{
				childTemplates.Add( norm );
			}
		}

		// Prefer model/body templates (e.g. petards/model/petard_body1.w2ent) over base/fx templates.
		foreach ( var child in childTemplates.OrderBy( p => p.Contains( "/model/", StringComparison.OrdinalIgnoreCase ) || p.Contains( "body", StringComparison.OrdinalIgnoreCase ) ? 0 : 1 ) )
		{
			var direct = PickVisibleMesh( index, library, child );
			if ( direct is not null )
				return direct;

			var nested = ResolveMeshFromTemplateImports( index, library, child, visited, depth + 1 );
			if ( nested is not null )
				return nested;
		}

		return fxMeshFallback;
	}

	static string? GetFallbackBombMesh( BundleIndex index )
	{
		lock ( StateLock )
		{
			if ( _fallbackBombMeshSearched )
				return _fallbackBombMesh;

			const string canonicalPetardMesh = "items/weapons/projectiles/petards/model/petard__body1_b1.w2mesh";
			if ( index.TryGet( canonicalPetardMesh, out _ ) )
			{
				_fallbackBombMesh = canonicalPetardMesh;
			}
			else
			{
				_fallbackBombMesh = index.Files.Keys
					.Where( p => p.EndsWith( ".w2mesh", StringComparison.OrdinalIgnoreCase ) && !p.StartsWith( "fx/", StringComparison.OrdinalIgnoreCase ) )
					.Where( p => p.Contains( "items/weapons/", StringComparison.OrdinalIgnoreCase )
						&& (p.Contains( "petard", StringComparison.OrdinalIgnoreCase ) || p.Contains( "bomb", StringComparison.OrdinalIgnoreCase )) )
					.OrderBy( p => p, StringComparer.Ordinal )
					.FirstOrDefault()
					?? index.Files.Keys
						.Where( p => p.EndsWith( ".w2mesh", StringComparison.OrdinalIgnoreCase ) && !p.StartsWith( "fx/", StringComparison.OrdinalIgnoreCase ) )
						.Where( p => p.Contains( "petard", StringComparison.OrdinalIgnoreCase ) )
						.OrderBy( p => p, StringComparer.Ordinal )
						.FirstOrDefault();
			}

			_fallbackBombMeshSearched = true;
			return _fallbackBombMesh;
		}
	}

	/// <summary>Loads the s&amp;box <see cref="Model"/> for a resolved <c>.w2mesh</c> path, returning null if unavailable.</summary>
	internal static Model? TryLoadMeshModel( string? meshPath )
	{
		if ( string.IsNullOrEmpty( meshPath ) )
			return null;

		try
		{
			var loaded = Model.Load( $"mount://witcher3/{meshPath}.vmdl" );
			return loaded is not null && loaded.IsValid() && !loaded.IsError ? loaded : null;
		}
		catch ( Exception ex )
		{
			Log.Warning( $"weapon mesh '{meshPath}': failed to load model: {ex.Message}" );
			return null;
		}
	}

	/// <summary>Console command verifying registered Witcher 3 mount weapon counts and loading sample steel sword, silver sword, crossbow, bomb, torch, and bolt prefabs.</summary>
	[ConCmd( "witcher3_weapons_test", Help = "Verify Witcher 3 mount weapon counts and load sample steel sword, silver sword, crossbow, bomb, torch, and bolt prefabs." )]
	public static void WeaponsTestCommand()
	{
		Witcher3Mount? mount;
		List<WeaponEntry> weapons;
		List<WeaponEntry> items;
		Dictionary<string, int> counts;

		lock ( StateLock )
		{
			mount = _mount;
			weapons = [.. _weapons];
			items = [.. _combatItems];
			counts = new Dictionary<string, int>( _countsByGroup, StringComparer.OrdinalIgnoreCase );
		}

		if ( mount is null || !mount.IsMounted )
		{
			Log.Warning( "[witcher3_weapons_test] Witcher 3 mount is not mounted." );
			return;
		}

		var mountedWeaponLoaders = mount.GetAll( ResourceType.PrefabFile ).Count( l => l.Tags.Contains( WeaponTag ) );
		var mountedItemLoaders = mount.GetAll( ResourceType.PrefabFile ).Count( l => l.Tags.Contains( ItemTag ) );
		var breakdown = string.Join( ", ", counts.OrderBy( kv => kv.Key, StringComparer.Ordinal ).Select( kv => $"{kv.Key}={kv.Value}" ) );

		Log.Info( $"[witcher3_weapons_test] Registered weapons={weapons.Count} (mount tag '{WeaponTag}'={mountedWeaponLoaders}), combat items={items.Count} (mount tag '{ItemTag}'={mountedItemLoaders})" );
		Log.Info( $"[witcher3_weapons_test] Breakdown: {breakdown}" );

		var samples = new List<(string Label, WeaponEntry? Entry)>
		{
			( "Steel Sword", PickSample( weapons, WeaponArchetype.SteelSword, "Long Steel Sword" ) ),
			( "Silver Sword", PickSample( weapons, WeaponArchetype.SilverSword, "Witcher Silver Sword" ) ),
			( "Crossbow", PickSample( weapons, WeaponArchetype.Crossbow, "Crossbow 1" ) ),
			( "Bomb (Petard)", PickSample( weapons, WeaponArchetype.Bomb, "Grapeshot 1" ) ),
			( "Torch", PickSample( weapons, WeaponArchetype.Torch, "Torch" ) ),
			( "Bolt (Item)", PickSample( items, WeaponArchetype.Bolt, "Bodkin Bolt" ) ),
		};

		var passed = 0;
		var total = 0;

		foreach ( var (label, entry) in samples )
		{
			total++;
			if ( entry is null )
			{
				Log.Warning( $"[witcher3_weapons_test] FAIL {label}: no registered entry found" );
				continue;
			}

			var fullPath = $"mount://witcher3/{entry.PrefabRelativePath}";
			try
			{
				var prefab = PrefabFile.Load( fullPath );
				if ( prefab is null || !prefab.IsValid() )
				{
					Log.Warning( $"[witcher3_weapons_test] FAIL {label}: PrefabFile.Load returned null/invalid for {fullPath}" );
					continue;
				}

				var scene = SceneUtility.GetPrefabScene( prefab );
				var title = prefab.GetMetadata( "Title" ) ?? "(none)";
				var preview = prefab.GetMetadata( "PreviewModel" ) ?? "(none)";
				var hasModel = scene?.GetComponentInChildren<ModelRenderer>()?.Model is { IsError: false };

				if ( entry.IsWeapon )
				{
					var weapon = scene?.GetComponent<BaseCombatWeapon>( true );
					var hasWm = weapon?.WorldModelPrefab is not null;
					var hasVm = weapon?.ViewModelPrefab is not null;
					var hasRb = scene?.GetComponent<Rigidbody>( true ) is not null;
					var ok = weapon is not null && hasModel;

					Log.Info( $"[witcher3_weapons_test] {(ok ? "OK" : "FAIL")} {label}: title='{title}', hold='{weapon?.HoldType}', slot={weapon?.PreferredSlot}, npc={weapon?.UsableByNpcs}, model={hasModel}, wm={hasWm}, vm={hasVm}, rb={hasRb}, preview='{preview}' ({fullPath})" );
					if ( ok ) passed++;
				}
				else
				{
					var invItem = scene?.GetComponent<BaseInventoryItem>( true );
					var hasRb = scene?.GetComponent<Rigidbody>( true ) is not null;
					var ok = invItem is not null && hasModel;

					Log.Info( $"[witcher3_weapons_test] {(ok ? "OK" : "FAIL")} {label}: title='{title}', item='{invItem?.DisplayName}', model={hasModel}, rb={hasRb}, preview='{preview}' ({fullPath})" );
					if ( ok ) passed++;
				}
			}
			catch ( Exception ex )
			{
				Log.Warning( $"[witcher3_weapons_test] FAIL {label}: {fullPath}: {ex.Message}" );
			}
		}

		Log.Info( $"[witcher3_weapons_test] Summary: {passed}/{total} samples passed" );
	}

	static WeaponEntry? PickSample( List<WeaponEntry> list, WeaponArchetype archetype, string preferredName )
		=> list.FirstOrDefault( e => e.Archetype == archetype && e.ItemName.Equals( preferredName, StringComparison.OrdinalIgnoreCase ) )
		?? list.FirstOrDefault( e => e.Archetype == archetype );

	static string BuildIndexJson()
	{
		List<WeaponEntry> weapons;
		List<WeaponEntry> items;
		Dictionary<string, int> counts;

		lock ( StateLock )
		{
			weapons = [.. _weapons];
			items = [.. _combatItems];
			counts = new Dictionary<string, int>( _countsByGroup, StringComparer.OrdinalIgnoreCase );
		}

		return DataSerializers.Json( new
		{
			weaponCount = weapons.Count,
			combatItemCount = items.Count,
			countsByGroup = counts.OrderBy( kv => kv.Key, StringComparer.Ordinal ).ToDictionary( kv => kv.Key, kv => kv.Value ),
			weapons = weapons.Select( w => new
			{
				name = w.ItemName,
				title = w.DisplayName,
				category = w.Category,
				group = w.Group,
				archetype = w.Archetype.ToString(),
				prefab = $"mount://witcher3/{w.PrefabRelativePath}",
				worldModelPrefab = $"mount://witcher3/{w.WorldModelRelativePath}",
				entity = w.EntityPath,
				slashing = w.SlashingDamage,
				silver = w.SilverDamage,
				piercing = w.PiercingDamage,
				bludgeoning = w.BludgeoningDamage,
				fire = w.FireDamage,
				physical = w.PhysicalDamage,
				weight = w.Weight,
				price = w.Price,
			} ).ToList(),
			items = items.Select( i => new
			{
				name = i.ItemName,
				title = i.DisplayName,
				category = i.Category,
				group = i.Group,
				archetype = i.Archetype.ToString(),
				prefab = $"mount://witcher3/{i.PrefabRelativePath}",
				entity = i.EntityPath,
				piercing = i.PiercingDamage,
				silver = i.SilverDamage,
				weight = i.Weight,
				price = i.Price,
			} ).ToList(),
		} );
	}

	/// <summary>Loads only item &amp; core weapon ability XML files (skipping NG+ trees and CSVs) so mount startup stays fast.</summary>
	static GameDefs LoadItemDefs( BundleIndex index )
	{
		var defs = new GameDefs();
		var paths = index.Files.Keys
			.Where( p => p.EndsWith( ".xml", StringComparison.OrdinalIgnoreCase ) )
			.Where( p => !GameDefs.IsNewGamePlus( p ) )
			.Where( IsWeaponDefXml )
			.OrderBy( p => p.StartsWith( "dlc/", StringComparison.OrdinalIgnoreCase ) ? 1 : 0 )
			.ThenBy( p => p, StringComparer.Ordinal );

		foreach ( var p in paths )
			defs.LoadFile( p, index.Read( p ) );

		return defs;
	}

	static bool IsWeaponDefXml( string path )
		=> path.Contains( "/items/", StringComparison.OrdinalIgnoreCase )
		|| path.Contains( "def_item", StringComparison.OrdinalIgnoreCase )
		|| path.Contains( "common_abilities", StringComparison.OrdinalIgnoreCase );

	/// <summary>Maps entity template stems (<c>nomansland_sword_lvl1</c>) to depot <c>.w2ent</c> paths, preferring <c>items/</c> paths.</summary>
	static Dictionary<string, string> BuildItemEntityStemMap( BundleIndex index )
	{
		var preferred = new Dictionary<string, string>( StringComparer.OrdinalIgnoreCase );
		var fallback = new Dictionary<string, string>( StringComparer.OrdinalIgnoreCase );

		foreach ( var path in index.Files.Keys )
		{
			if ( !path.EndsWith( ".w2ent", StringComparison.OrdinalIgnoreCase ) )
				continue;

			var slash = path.LastIndexOf( '/' );
			var stem = path[( slash + 1 )..^".w2ent".Length];
			if ( string.IsNullOrEmpty( stem ) )
				continue;

			if ( path.StartsWith( "items/", StringComparison.OrdinalIgnoreCase ) || path.Contains( "/items/", StringComparison.OrdinalIgnoreCase ) )
				preferred.TryAdd( stem, path );
			else
				fallback.TryAdd( stem, path );
		}

		foreach ( var (stem, path) in fallback )
			preferred.TryAdd( stem, path );

		return preferred;
	}

	static string? ResolveEntityPath( ItemDef item, BundleIndex index, Dictionary<string, string> entityByStem )
	{
		var candidates = new[]
		{
			item.EquipTemplate,
			item.Attrs.GetValueOrDefault( "hold_template" ),
			item.Attrs.GetValueOrDefault( "template" ),
		};

		foreach ( var raw in candidates )
		{
			if ( string.IsNullOrWhiteSpace( raw ) )
				continue;

			var trimmed = raw.Trim();
			if ( trimmed.Contains( '/' ) || trimmed.Contains( '\\' ) || trimmed.EndsWith( ".w2ent", StringComparison.OrdinalIgnoreCase ) )
			{
				var norm = BundleIndex.NormalizePath( trimmed );
				if ( !norm.EndsWith( ".w2ent", StringComparison.OrdinalIgnoreCase ) )
					norm += ".w2ent";
				if ( index.TryGet( norm, out _ ) )
					return norm;
			}

			if ( entityByStem.TryGetValue( trimmed, out var path ) )
				return path;
		}

		return null;
	}

	static bool TryClassify( ItemDef item, out WeaponArchetype archetype, out string group, out bool isWeapon )
	{
		switch ( item.Category.ToLowerInvariant() )
		{
			case "steelsword":
				archetype = WeaponArchetype.SteelSword;
				group = "steelswords";
				isWeapon = true;
				return true;

			case "silversword":
				archetype = WeaponArchetype.SilverSword;
				group = "silverswords";
				isWeapon = true;
				return true;

			case "crossbow":
				archetype = WeaponArchetype.Crossbow;
				group = "crossbows";
				isWeapon = true;
				return true;

			case "bow":
				archetype = WeaponArchetype.Bow;
				group = "crossbows";
				isWeapon = true;
				return true;

			case "petard":
				archetype = WeaponArchetype.Bomb;
				group = "bombs";
				isWeapon = true;
				return true;

			case "secondary":
			case "blunt1h":
			case "axe1h":
			case "cleaver1h":
				archetype = WeaponArchetype.MeleeOneHanded;
				group = "melee";
				isWeapon = true;
				return true;

			case "axe2h":
			case "hammer2h":
			case "spear2h":
			case "halberd2h":
			case "staff2h":
			case "polearm":
				archetype = WeaponArchetype.MeleeTwoHanded;
				group = "melee";
				isWeapon = true;
				return true;

			case "usable":
				if ( IsTorchOrHeldUtility( item ) )
				{
					archetype = WeaponArchetype.Torch;
					group = "torches";
					isWeapon = true;
					return true;
				}
				break;

			case "bolt":
				archetype = WeaponArchetype.Bolt;
				group = "bolts";
				isWeapon = false;
				return true;

			case "shield":
				archetype = WeaponArchetype.Shield;
				group = "shields";
				isWeapon = false;
				return true;
		}

		archetype = default;
		group = "";
		isWeapon = false;
		return false;
	}

	static bool IsTorchOrHeldUtility( ItemDef item )
	{
		if ( item.HasTag( "UI_Torch" ) || item.HasTag( "QuickSlot" ) )
			return true;

		var name = item.Name;
		return name.Contains( "torch", StringComparison.OrdinalIgnoreCase )
			|| name.Contains( "lantern", StringComparison.OrdinalIgnoreCase )
			|| name.Contains( "lamp", StringComparison.OrdinalIgnoreCase )
			|| name.Contains( "horn", StringComparison.OrdinalIgnoreCase );
	}

	static float StatValue( Dictionary<string, AttrTriple> stats, string key )
		=> stats.TryGetValue( key, out var triple ) ? (float)( triple.Base + triple.Add ) : 0f;

	static string SanitizeSlug( string name )
	{
		var sb = new StringBuilder( name.Length );
		var prevUnderscore = false;
		foreach ( var ch in name )
		{
			if ( char.IsLetterOrDigit( ch ) )
			{
				sb.Append( char.ToLowerInvariant( ch ) );
				prevUnderscore = false;
			}
			else if ( !prevUnderscore && sb.Length > 0 )
			{
				sb.Append( '_' );
				prevUnderscore = true;
			}
		}

		return sb.ToString().Trim( '_' );
	}

	static string MakeUniqueSlug( string folder, string baseSlug, HashSet<string> usedPaths )
	{
		var candidate = baseSlug;
		var suffix = 2;
		while ( !usedPaths.Add( $"{folder}/{candidate}" ) )
			candidate = $"{baseSlug}_{suffix++}";
		return candidate;
	}

	static string FormatDisplayName( string rawName )
	{
		var cleaned = rawName.Replace( '_', ' ' ).Trim();
		if ( cleaned.Length == 0 )
			return "Witcher 3 Weapon";

		// If the name is all lowercase (e.g. "crossbow_01" or "torch"), title-case it nicely.
		if ( cleaned.All( c => !char.IsUpper( c ) ) )
			return CultureInfo.InvariantCulture.TextInfo.ToTitleCase( cleaned );

		return cleaned;
	}

	static string BuildDescription(
		WeaponArchetype archetype,
		string category,
		float slashing,
		float silver,
		float piercing,
		float bludgeoning,
		float fire,
		float physical,
		float weight )
	{
		var parts = new List<string> { $"The Witcher 3 ({category})" };
		if ( slashing > 0 ) parts.Add( $"Slashing {slashing:0}" );
		if ( silver > 0 ) parts.Add( $"Silver {silver:0}" );
		if ( piercing > 0 ) parts.Add( $"Piercing {piercing:0}" );
		if ( bludgeoning > 0 ) parts.Add( $"Bludgeoning {bludgeoning:0}" );
		if ( fire > 0 ) parts.Add( $"Fire {fire:0}" );
		if ( physical > 0 ) parts.Add( $"Physical {physical:0}" );
		if ( weight > 0 ) parts.Add( $"Weight {weight:0.##}" );
		return string.Join( " · ", parts );
	}
}

/// <summary>Builds a lazy <see cref="PrefabFile"/> for a Witcher 3 weapon (<see cref="Witcher3Weapon"/> : <see cref="BaseCombatWeapon"/>).</summary>
sealed class WeaponPrefabLoader( WeaponLoader.WeaponEntry entry ) : ResourceLoader<Witcher3Mount>
{
	PrefabFile? _prefab;

	protected override object Load()
	{
		Witcher3Mount.Trace( "weapon", Path );

		var meshPath = WeaponLoader.ResolvePrimaryMesh( Host, entry );
		var model = WeaponLoader.TryLoadMeshModel( meshPath );
		var previewModelPath = meshPath is not null ? $"mount://witcher3/{meshPath}.vmdl" : null;

		// Load companion world/view model part prefabs before opening our PrefabBuilder scope.
		var worldModelPrefab = GameObject.GetPrefab( $"mount://witcher3/{entry.WorldModelRelativePath}" );
		var viewModelPrefab = GameObject.GetPrefab( $"mount://witcher3/{entry.ViewModelRelativePath}" );

		var builder = new PrefabBuilder()
			.WithName( Path )
			.WithMetadata( "Title", entry.DisplayName )
			.WithMetadata( "Description", entry.Description )
			.WithMetadata( "Group", "The Witcher 3" );

		if ( previewModelPath is not null )
			builder.WithMetadata( "PreviewModel", previewModelPath );

		using ( builder.Scope() )
		{
			var root = new GameObject( true, entry.Slug );
			var weapon = root.Components.Create<Witcher3Weapon>();

			weapon.DisplayName = entry.DisplayName;
			weapon.ItemName = entry.ItemName;
			weapon.ItemCategory = entry.Category;
			weapon.EntityTemplatePath = entry.EntityPath;
			weapon.MeshPath = meshPath ?? "";
			weapon.SlashingDamage = entry.SlashingDamage;
			weapon.SilverDamage = entry.SilverDamage;
			weapon.PiercingDamage = entry.PiercingDamage;
			weapon.BludgeoningDamage = entry.BludgeoningDamage;
			weapon.FireDamage = entry.FireDamage;
			weapon.FrostDamage = entry.FrostDamage;
			weapon.ElementalDamage = entry.ElementalDamage;
			weapon.PhysicalDamage = entry.PhysicalDamage;
			weapon.ArmorReduction = entry.ArmorReduction;
			weapon.ItemWeight = entry.Weight;
			weapon.ItemPrice = entry.Price;
			weapon.Value = Math.Clamp( entry.Price / 10, 1, 100 );
			weapon.WorldModelPrefab = worldModelPrefab;
			weapon.ViewModelPrefab = viewModelPrefab;

			ConfigureWeaponArchetype( weapon, entry );

			// World pickup physics: BaseCombatWeapon.Physics automatically disables these while held and restores on drop.
			var rb = root.Components.Create<Rigidbody>();
			rb.MassOverride = Math.Clamp( entry.Weight * 2f, 0.5f, 15f );

			if ( model is not null )
			{
				var collider = root.Components.Create<ModelCollider>();
				collider.Model = model;
			}
			else
			{
				var box = root.Components.Create<BoxCollider>();
				box.Scale = new Vector3( 12f, 12f, 36f );
			}

			// Standalone world-drop visual hidden while held in hands.
			var standalone = new GameObject( root, true, "standalone_wm" );
			var renderer = standalone.Components.Create<ModelRenderer>();
			if ( model is not null )
				renderer.Model = model;

			if ( entry.Archetype == WeaponLoader.WeaponArchetype.Torch )
			{
				var lightGo = new GameObject( standalone, true, "torch_light" );
				lightGo.LocalPosition = new Vector3( 0f, 0f, 24f );
				var light = lightGo.Components.Create<PointLight>();
				light.LightColor = new Color( 1.0f, 0.62f, 0.24f );
				light.Radius = 320f;
				light.Shadows = false;
			}

			weapon.DroppedGameObject = standalone;
		}

		return _prefab = builder.Create() ?? throw new InvalidOperationException( $"{Path}: could not create weapon prefab" );
	}

	static void ConfigureWeaponArchetype( Witcher3Weapon weapon, WeaponLoader.WeaponEntry e )
	{
		switch ( e.Archetype )
		{
			case WeaponLoader.WeaponArchetype.SteelSword:
			case WeaponLoader.WeaponArchetype.SilverSword:
			case WeaponLoader.WeaponArchetype.MeleeOneHanded:
			{
				var dmg = MathF.Max( 20f, MathF.Max( e.SlashingDamage, MathF.Max( e.SilverDamage, e.BludgeoningDamage ) ) * 0.45f );
				weapon.WeaponKind = "melee";
				weapon.HoldType = WeaponHolds.Melee;
				weapon.Handedness = BaseCombatWeapon.WeaponHandedness.Right;
				weapon.PreferredSlot = 0;
				weapon.UsesAmmo = false;
				weapon.PrimaryAutomatic = true;
				weapon.PrimaryDelay = 0.42f;
				weapon.SecondaryDelay = 0.80f;
				weapon.DeployTime = 0.30f;
				weapon.MeleeDamage = Math.Clamp( dmg, 18f, 120f );
				weapon.MeleeRange = 92f;
				weapon.MeleeRadius = 16f;
				weapon.MeleeForce = 420f;
				weapon.UsableByNpcs = false;
				weapon.AttackDamageTags = e.Archetype == WeaponLoader.WeaponArchetype.SilverSword
					? ["slash", "silver", "melee"]
					: ["slash", "melee"];
				break;
			}

			case WeaponLoader.WeaponArchetype.MeleeTwoHanded:
			{
				var dmg = MathF.Max( 32f, MathF.Max( e.SlashingDamage, MathF.Max( e.BludgeoningDamage, e.PiercingDamage ) ) * 0.55f );
				weapon.WeaponKind = "melee";
				weapon.HoldType = WeaponHolds.MeleeTwoHanded;
				weapon.Handedness = BaseCombatWeapon.WeaponHandedness.Both;
				weapon.PreferredSlot = 0;
				weapon.UsesAmmo = false;
				weapon.PrimaryAutomatic = true;
				weapon.PrimaryDelay = 0.65f;
				weapon.SecondaryDelay = 1.05f;
				weapon.DeployTime = 0.40f;
				weapon.MeleeDamage = Math.Clamp( dmg, 28f, 150f );
				weapon.MeleeRange = 112f;
				weapon.MeleeRadius = 18f;
				weapon.MeleeForce = 650f;
				weapon.UsableByNpcs = false;
				weapon.AttackDamageTags = ["slash", "blunt", "melee"];
				break;
			}

			case WeaponLoader.WeaponArchetype.Crossbow:
			case WeaponLoader.WeaponArchetype.Bow:
			{
				var dmg = MathF.Max( 28f, MathF.Max( e.PiercingDamage, e.SilverDamage ) * 0.8f );
				weapon.WeaponKind = "crossbow";
				weapon.HoldType = e.Archetype == WeaponLoader.WeaponArchetype.Bow ? WeaponHolds.Rifle : WeaponHolds.PistolTwoHanded;
				weapon.Handedness = BaseCombatWeapon.WeaponHandedness.Both;
				weapon.PreferredSlot = 1;
				weapon.UsesAmmo = true;
				weapon.UsesClips = true;
				weapon.ClipMaxSize = 1;
				weapon.StartingAmmo = Math.Max( 20, e.AmmoCount * 6 );
				weapon.PrimaryAutomatic = false;
				weapon.PrimaryDelay = 0.35f;
				weapon.ReloadTime = 1.05f;
				weapon.DeployTime = 0.35f;
				weapon.AutoReload = true;
				weapon.UsableByNpcs = true;
				weapon.Ballistics = new BaseCombatWeapon.BallisticConfig
				{
					Damage = Math.Clamp( dmg, 24f, 110f ),
					Pellets = 1,
					Range = 3200f,
					Radius = 2.0f,
					Force = 650f,
					SpreadBase = new Vector2( 0.4f, 0.4f ),
					SpreadGrowth = new Vector2( 1.2f, 1.2f ),
					SpreadRecovery = 0.35f,
				};
				weapon.Npc = new BaseCombatWeapon.NpcUsage
				{
					MinRange = 120f,
					MaxRange = 1600f,
					BurstMin = 1,
					BurstMax = 1,
					RestMin = 0.9f,
					RestMax = 1.6f,
					SpreadScale = 2.5f,
					CanBePickedUp = true,
				};
				weapon.AttackDamageTags = ["piercing", "bolt"];
				break;
			}

			case WeaponLoader.WeaponArchetype.Bomb:
			{
				var blastDmg = MathF.Max( 75f, ( e.PhysicalDamage + e.FireDamage + e.SilverDamage ) * 0.25f );
				weapon.WeaponKind = "bomb";
				weapon.HoldType = WeaponHolds.Throwable;
				weapon.Handedness = BaseCombatWeapon.WeaponHandedness.Right;
				weapon.PreferredSlot = 4;
				weapon.UsesAmmo = true;
				weapon.UsesClips = false;
				weapon.StartingAmmo = Math.Clamp( e.AmmoCount, 2, 10 );
				weapon.PrimaryAutomatic = false;
				weapon.PrimaryDelay = 0.95f;
				weapon.DeployTime = 0.25f;
				weapon.MeleeDamage = Math.Clamp( blastDmg, 55f, 220f );
				weapon.BombBlastRadius = 240f;
				weapon.BombThrowSpeed = 760f;
				weapon.BombFuseSeconds = 1.5f;
				weapon.UsableByNpcs = false;
				weapon.AttackDamageTags = e.FireDamage > 0 ? ["blast", "fire"] : ["blast"];
				break;
			}

			case WeaponLoader.WeaponArchetype.Torch:
			{
				weapon.WeaponKind = "torch";
				weapon.HoldType = WeaponHolds.Item;
				weapon.Handedness = BaseCombatWeapon.WeaponHandedness.Left;
				weapon.PreferredSlot = 5;
				weapon.UsesAmmo = false;
				weapon.PrimaryAutomatic = false;
				weapon.PrimaryDelay = 0.30f;
				weapon.SecondaryDelay = 0.60f;
				weapon.DeployTime = 0.25f;
				weapon.MeleeDamage = 12f;
				weapon.MeleeRange = 75f;
				weapon.MeleeRadius = 14f;
				weapon.MeleeForce = 240f;
				weapon.UsableByNpcs = false;
				weapon.AttackDamageTags = ["fire", "blunt", "melee"];
				break;
			}
		}
	}

	protected override void Shutdown()
	{
		PrefabBuilder.Destroy( _prefab );
		_prefab = null;
		base.Shutdown();
	}
}

/// <summary>Builds the companion world-model (<c>_wm.prefab</c>) or first-person view-model (<c>_vm.prefab</c>) part prefab for a Witcher 3 weapon.</summary>
sealed class WeaponPartPrefabLoader( WeaponLoader.WeaponEntry entry, bool isViewModel ) : ResourceLoader<Witcher3Mount>
{
	PrefabFile? _prefab;

	protected override object Load()
	{
		var meshPath = WeaponLoader.ResolvePrimaryMesh( Host, entry );
		var model = WeaponLoader.TryLoadMeshModel( meshPath );

		var builder = new PrefabBuilder().WithName( Path );
		using ( builder.Scope() )
		{
			var root = new GameObject( true, isViewModel ? $"{entry.Slug}_vm" : $"{entry.Slug}_wm" );
			var weaponModel = root.Components.Create<BaseWeaponModel>();

			// Witcher 3 weapons do not emit modern firearm muzzle flashes or brass casings.
			weaponModel.MuzzleEffect = null;
			weaponModel.EjectBrass = null;
			if ( entry.Archetype is not ( WeaponLoader.WeaponArchetype.Crossbow or WeaponLoader.WeaponArchetype.Bow ) )
				weaponModel.TracerEffect = null;

			var meshGo = new GameObject( root, true, "mesh" );
			if ( isViewModel )
			{
				meshGo.LocalPosition = entry.Archetype switch
				{
					WeaponLoader.WeaponArchetype.Crossbow or WeaponLoader.WeaponArchetype.Bow => new Vector3( 22f, -8f, -10f ),
					WeaponLoader.WeaponArchetype.Bomb => new Vector3( 20f, -10f, -12f ),
					WeaponLoader.WeaponArchetype.Torch => new Vector3( 20f, 12f, -12f ),
					_ => new Vector3( 24f, -12f, -14f ),
				};
				meshGo.LocalRotation = entry.Archetype switch
				{
					WeaponLoader.WeaponArchetype.Crossbow or WeaponLoader.WeaponArchetype.Bow => Rotation.From( 0f, 0f, 0f ),
					_ => Rotation.From( -18f, 0f, -8f ),
				};
			}

			var renderer = meshGo.Components.Create<ModelRenderer>();
			if ( model is not null )
				renderer.Model = model;

			if ( entry.Archetype is WeaponLoader.WeaponArchetype.Crossbow or WeaponLoader.WeaponArchetype.Bow )
			{
				var muzzle = new GameObject( meshGo, true, "muzzle" );
				muzzle.LocalPosition = new Vector3( 20f, 0f, 2f );
				weaponModel.MuzzleGameObject = muzzle;
			}
			else if ( entry.Archetype == WeaponLoader.WeaponArchetype.Torch )
			{
				var lightGo = new GameObject( meshGo, true, "torch_light" );
				lightGo.LocalPosition = new Vector3( 0f, 0f, 24f );
				var light = lightGo.Components.Create<PointLight>();
				light.LightColor = new Color( 1.0f, 0.62f, 0.24f );
				light.Radius = 360f;
				light.Shadows = !isViewModel;
			}
		}

		return _prefab = builder.Create() ?? throw new InvalidOperationException( $"{Path}: could not create weapon part prefab" );
	}

	protected override void Shutdown()
	{
		PrefabBuilder.Destroy( _prefab );
		_prefab = null;
		base.Shutdown();
	}
}

/// <summary>Builds a lazy <see cref="PrefabFile"/> for a Witcher 3 related combat item (crossbow bolt, shield).</summary>
sealed class CombatItemPrefabLoader( WeaponLoader.WeaponEntry entry ) : ResourceLoader<Witcher3Mount>
{
	PrefabFile? _prefab;

	protected override object Load()
	{
		Witcher3Mount.Trace( "combat_item", Path );

		var meshPath = WeaponLoader.ResolvePrimaryMesh( Host, entry );
		var model = WeaponLoader.TryLoadMeshModel( meshPath );
		var previewModelPath = meshPath is not null ? $"mount://witcher3/{meshPath}.vmdl" : null;

		var builder = new PrefabBuilder()
			.WithName( Path )
			.WithMetadata( "Title", entry.DisplayName )
			.WithMetadata( "Description", entry.Description )
			.WithMetadata( "Group", "The Witcher 3" );

		if ( previewModelPath is not null )
			builder.WithMetadata( "PreviewModel", previewModelPath );

		using ( builder.Scope() )
		{
			var root = new GameObject( true, entry.Slug );
			var item = root.Components.Create<Witcher3CombatItem>();
			item.DisplayName = entry.DisplayName;
			item.ItemName = entry.ItemName;
			item.ItemCategory = entry.Category;
			item.EntityTemplatePath = entry.EntityPath;
			item.MeshPath = meshPath ?? "";
			item.PiercingDamage = entry.PiercingDamage;
			item.SilverDamage = entry.SilverDamage;
			item.ItemWeight = entry.Weight;
			item.ItemPrice = entry.Price;
			item.Value = Math.Clamp( entry.Price / 10, 1, 50 );

			var renderer = root.Components.Create<ModelRenderer>();
			if ( model is not null )
				renderer.Model = model;

			var rb = root.Components.Create<Rigidbody>();
			rb.MassOverride = Math.Clamp( entry.Weight * 2f, 0.2f, 10f );

			if ( model is not null )
			{
				var collider = root.Components.Create<ModelCollider>();
				collider.Model = model;
			}
			else
			{
				var box = root.Components.Create<BoxCollider>();
				box.Scale = new Vector3( 8f, 8f, 16f );
			}
		}

		return _prefab = builder.Create() ?? throw new InvalidOperationException( $"{Path}: could not create combat item prefab" );
	}

	protected override void Shutdown()
	{
		PrefabBuilder.Destroy( _prefab );
		_prefab = null;
		base.Shutdown();
	}
}

/// <summary>
/// Engine-exposed <see cref="BaseCombatWeapon"/> component for mounted Witcher 3 weapons
/// (steel swords, silver swords, secondary melee weapons, crossbows, bombs/petards, and torches).
/// </summary>
[Title( "Witcher 3 Weapon" )]
[Group( "Witcher 3" )]
[Icon( "sports_martial_arts" )]
public sealed class Witcher3Weapon : BaseCombatWeapon
{
	[Property, Group( "Witcher 3" )] public string ItemName { get; set; } = "";
	[Property, Group( "Witcher 3" )] public string ItemCategory { get; set; } = "";
	[Property, Group( "Witcher 3" )] public string WeaponKind { get; set; } = "melee";
	[Property, Group( "Witcher 3" )] public float SlashingDamage { get; set; }
	[Property, Group( "Witcher 3" )] public float SilverDamage { get; set; }
	[Property, Group( "Witcher 3" )] public float PiercingDamage { get; set; }
	[Property, Group( "Witcher 3" )] public float BludgeoningDamage { get; set; }
	[Property, Group( "Witcher 3" )] public float FireDamage { get; set; }
	[Property, Group( "Witcher 3" )] public float FrostDamage { get; set; }
	[Property, Group( "Witcher 3" )] public float ElementalDamage { get; set; }
	[Property, Group( "Witcher 3" )] public float PhysicalDamage { get; set; }
	[Property, Group( "Witcher 3" )] public float ArmorReduction { get; set; }
	[Property, Group( "Witcher 3" )] public float ItemWeight { get; set; }
	[Property, Group( "Witcher 3" )] public int ItemPrice { get; set; }
	[Property, Group( "Witcher 3" )] public string EntityTemplatePath { get; set; } = "";
	[Property, Group( "Witcher 3" )] public string MeshPath { get; set; } = "";

	[Property, Feature( "WorldModel" )] public GameObject? DroppedGameObject { get; set; }

	[Property, Group( "Combat" )] public float MeleeRange { get; set; } = 90f;
	[Property, Group( "Combat" )] public float MeleeRadius { get; set; } = 16f;
	[Property, Group( "Combat" )] public float MeleeDamage { get; set; } = 32f;
	[Property, Group( "Combat" )] public float MeleeForce { get; set; } = 420f;
	[Property, Group( "Combat" )] public float BombBlastRadius { get; set; } = 240f;
	[Property, Group( "Combat" )] public float BombThrowSpeed { get; set; } = 760f;
	[Property, Group( "Combat" )] public float BombFuseSeconds { get; set; } = 1.5f;

	public bool TorchLit { get; set; } = true;

	protected override void CreateWorldModel()
	{
		if ( DroppedGameObject.IsValid() )
			DroppedGameObject.Enabled = false;

		base.CreateWorldModel();
		if ( WeaponKind == "torch" )
			ApplyTorchLightState( TorchLit );
	}

	protected override void CreateViewModel()
	{
		base.CreateViewModel();
		if ( WeaponKind == "torch" )
			ApplyTorchLightState( TorchLit );
	}

	protected override void DestroyWorldModel()
	{
		base.DestroyWorldModel();

		if ( DroppedGameObject.IsValid() )
			DroppedGameObject.Enabled = true;
	}

	public override void PrimaryAttack()
	{
		switch ( WeaponKind )
		{
			case "crossbow":
				base.PrimaryAttack();
				return;

			case "melee":
				PerformMeleeStrike( MeleeDamage, MeleeForce );
				return;

			case "bomb":
				if ( IsHeld && !TakePrimaryAmmo() )
					return;
				ShootEffects();
				if ( Networking.IsHost )
					SpawnThrownBomb( AimRay.Position, AimRay.Forward );
				return;

			case "torch":
				TorchLit = !TorchLit;
				ApplyTorchLightState( TorchLit );
				return;

			default:
				PerformMeleeStrike( MeleeDamage, MeleeForce );
				return;
		}
	}

	public override void SecondaryAttack()
	{
		if ( WeaponKind == "melee" )
			PerformMeleeStrike( MeleeDamage * 1.5f, MeleeForce * 1.35f );
		else if ( WeaponKind == "torch" )
			PerformMeleeStrike( MeleeDamage, MeleeForce );
	}

	void PerformMeleeStrike( float damage, float force )
	{
		var tr = BulletTrace( AimRay, MeleeRange, MeleeRadius ).Run();
		if ( tr.Hit )
			ShootBullet( tr, damage, force, AttackDamageTags, hitboxTags: false );

		ShootEffects();
	}

	void ApplyTorchLightState( bool lit )
	{
		if ( DroppedGameObject.IsValid() )
			foreach ( var light in DroppedGameObject.GetComponentsInChildren<PointLight>( true ) )
				light.Enabled = lit;

		if ( WorldModel.IsValid() )
			foreach ( var light in WorldModel.GetComponentsInChildren<PointLight>( true ) )
				light.Enabled = lit;

		if ( ViewModel.IsValid() )
			foreach ( var light in ViewModel.GetComponentsInChildren<PointLight>( true ) )
				light.Enabled = lit;
	}

	void SpawnThrownBomb( Vector3 origin, Vector3 direction )
	{
		if ( Scene is null )
			return;

		var bombGo = new GameObject( true, $"{ItemName}_thrown" );
		bombGo.WorldPosition = origin + direction * 24f;
		bombGo.WorldRotation = Rotation.LookAt( direction, Vector3.Up );

		var renderer = bombGo.Components.Create<ModelRenderer>();
		if ( !string.IsNullOrEmpty( MeshPath ) )
		{
			var model = Model.Load( $"mount://witcher3/{MeshPath}.vmdl" );
			if ( model is not null && model.IsValid() && !model.IsError )
				renderer.Model = model;
		}

		var collider = bombGo.Components.Create<SphereCollider>();
		collider.Radius = 6f;

		var rb = bombGo.Components.Create<Rigidbody>();
		rb.MassOverride = 1.2f;
		rb.Velocity = direction * BombThrowSpeed + Vector3.Up * 140f;
		rb.AngularVelocity = Vector3.Random * 8f;

		var proj = bombGo.Components.Create<Witcher3BombProjectile>();
		proj.Damage = MeleeDamage;
		proj.BlastRadius = BombBlastRadius;
		proj.FuseSeconds = BombFuseSeconds;
		proj.AttackerObject = Attacker;
		proj.WeaponObject = GameObject;
		proj.DamageTags = AttackDamageTags is { IsEmpty: false } ? new TagSet( AttackDamageTags.TryGetAll() ) : ["blast"];

		bombGo.NetworkSpawn();
	}
}

/// <summary>Host-authoritative timed fuse for thrown Witcher 3 bombs (petards).</summary>
[Title( "Witcher 3 Bomb Projectile" )]
[Group( "Witcher 3" )]
public sealed class Witcher3BombProjectile : Component
{
	[Property] public float Damage { get; set; } = 85f;
	[Property] public float BlastRadius { get; set; } = 240f;
	[Property] public float FuseSeconds { get; set; } = 1.5f;

	public GameObject? AttackerObject { get; set; }
	public GameObject? WeaponObject { get; set; }
	public TagSet? DamageTags { get; set; }

	TimeUntil _detonateAt;
	bool _detonated;

	protected override void OnStart()
	{
		_detonateAt = FuseSeconds;
	}

	protected override void OnUpdate()
	{
		if ( _detonated || !Networking.IsHost )
			return;

		if ( _detonateAt )
			Detonate();
	}

	void Detonate()
	{
		_detonated = true;
		var center = WorldPosition;
		var radius = MathF.Max( 32f, BlastRadius );

		var hitObjects = new HashSet<GameObject>();
		foreach ( var tr in Scene.Trace.Sphere( radius, center, center ).RunAll() )
		{
			var target = tr.GameObject;
			if ( !target.IsValid() || target == GameObject )
				continue;

			var root = target.Root;
			if ( !hitObjects.Add( root ) )
				continue;

			var delta = target.WorldPosition - center;
			var dist = delta.Length;
			var falloff = Math.Clamp( 1f - dist / radius, 0.15f, 1f );
			var dir = dist > 0.01f ? delta / dist : Vector3.Up;

			if ( target.GetComponentInParent<IDamageable>() is { } damageable )
			{
				damageable.OnDamage( new DamageInfo( Damage * falloff, AttackerObject ?? GameObject, WeaponObject ?? GameObject )
				{
					Position = target.WorldPosition,
					Origin = center,
					Tags = DamageTags ?? ["blast"],
				} );
			}

			if ( target.GetComponentInParent<Rigidbody>() is { } body )
				body.ApplyImpulseAt( target.WorldPosition, ( dir + Vector3.Up * 0.35f ).Normal * ( 900f * falloff ) );
		}

		GameObject.Destroy();
	}
}

/// <summary>Engine-exposed <see cref="BaseInventoryItem"/> component for Witcher 3 combat items (crossbow bolts, shields).</summary>
[Title( "Witcher 3 Combat Item" )]
[Group( "Witcher 3" )]
[Icon( "inventory_2" )]
public sealed class Witcher3CombatItem : BaseInventoryItem
{
	[Property, Group( "Witcher 3" )] public string ItemName { get; set; } = "";
	[Property, Group( "Witcher 3" )] public string ItemCategory { get; set; } = "";
	[Property, Group( "Witcher 3" )] public float PiercingDamage { get; set; }
	[Property, Group( "Witcher 3" )] public float SilverDamage { get; set; }
	[Property, Group( "Witcher 3" )] public float ItemWeight { get; set; }
	[Property, Group( "Witcher 3" )] public int ItemPrice { get; set; }
	[Property, Group( "Witcher 3" )] public string EntityTemplatePath { get; set; } = "";
	[Property, Group( "Witcher 3" )] public string MeshPath { get; set; } = "";
}
