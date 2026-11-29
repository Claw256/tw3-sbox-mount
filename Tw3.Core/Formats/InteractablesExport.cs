using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Tw3.Archive;
using Tw3.CR2W;

namespace Tw3.Formats;

/// <summary>
/// One interactive gameplay entity placed in a world layer: containers, herbs, doors, fast-travel signposts,
/// notice boards, places of power / monster nests, campfires / interactive lights, triggers, and waypoints.
/// Coordinates are RED engine metres (<see cref="Pos"/> = <c>[x, y, z]</c>, X east, Y north, Z up) and
/// Euler angles in degrees (<see cref="Rot"/> = <c>[pitch, yaw, roll]</c>).
/// </summary>
public sealed record InteractableRecord(
	string Category,
	string EntityClass,
	string Layer,
	string? Template,
	string Name,
	IReadOnlyList<string> Tags,
	float[] Pos,
	float[] Rot,
	Dictionary<string, object>? Extra );

/// <summary>Counts and diagnostics for one <see cref="InteractablesExport.Build"/> run.</summary>
public sealed class InteractablesStats
{
	public int Layers;
	public int LayerFailures;
	public int Entities;
	public int Total;
	public Dictionary<string, int> ByCategory { get; } = new( StringComparer.Ordinal );
	public List<string> FailureMessages { get; } = [];

	public void Bump( string category )
	{
		Total++;
		ByCategory[category] = ByCategory.GetValueOrDefault( category ) + 1;
	}
}

/// <summary>
/// Scans a world's <c>.w2l</c> layers (and caches <c>.w2ent</c> template metadata) to extract interactive gameplay entities.
/// No engine dependency; used by <c>mount://witcher3/data/interactables/&lt;world&gt;.json</c>.
/// </summary>
public static class InteractablesExport
{
	static readonly JsonSerializerOptions JsonOptions = new()
	{
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
		DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
		Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
	};

	static readonly JsonSerializerOptions IndentedJsonOptions = new()
	{
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
		DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
		Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
		WriteIndented = true,
	};

	static readonly HashSet<string> ContainerClasses = new( StringComparer.OrdinalIgnoreCase )
	{
		"W3Container",
		"W3ActorRemains",
		"W3AnimatedContainer",
		"W3TreasureHuntContainer",
		"W3Chest",
	};

	static readonly HashSet<string> HerbClasses = new( StringComparer.OrdinalIgnoreCase )
	{
		"W3Herb",
	};

	static readonly HashSet<string> DoorClasses = new( StringComparer.OrdinalIgnoreCase )
	{
		"W3Door",
		"W3NewDoor",
		"W3LockableEntity",
	};

	static readonly HashSet<string> SignpostClasses = new( StringComparer.OrdinalIgnoreCase )
	{
		"W3FastTravelEntity",
	};

	static readonly HashSet<string> NoticeBoardClasses = new( StringComparer.OrdinalIgnoreCase )
	{
		"W3NoticeBoard",
	};

	static readonly HashSet<string> PlaceOfPowerClasses = new( StringComparer.OrdinalIgnoreCase )
	{
		"W3PlaceOfPower",
		"CMajorPlaceOfPowerEntity",
		"W3MonsterNest",
		"CMonsterNestEntity",
	};

	static readonly HashSet<string> MonsterNestClasses = new( StringComparer.OrdinalIgnoreCase )
	{
		"W3MonsterNest",
		"CMonsterNestEntity",
	};

	static readonly HashSet<string> CampfireClasses = new( StringComparer.OrdinalIgnoreCase )
	{
		"W3CampfirePlace",
		"W3Campfire",
		"W3POI_BanditCampfireEntity",
		"W3Torch",
	};

	sealed class TemplateSummary
	{
		public string EntityType { get; init; } = "";
		public string EntityClass { get; init; } = "";
		public Cr2wStruct EntityProperties { get; init; } = new( [] );
		public List<string> Tags { get; } = [];
		public bool HasDoorComponent { get; init; }
		public string? DoorActionName { get; init; }
		public bool HasInteractiveLight { get; init; }
		public bool? LightOn { get; init; }
		public string? LightActionName { get; init; }
		public bool HasTriggerComponent { get; init; }
		public bool HasWaypointComponent { get; init; }
		public List<string> ComponentTags { get; } = [];
		public string? MatchedComponentName { get; init; }
	}

	/// <summary>Builds the interactable entity records of one world. <paramref name="prefix"/> is the layer folder (<c>levels/&lt;world&gt;/</c>).</summary>
	public static List<InteractableRecord> Build( BundleIndex index, string worldPath, string prefix, InteractablesStats stats )
	{
		var world = W2World.Parse( index.Read( worldPath ) );
		var layers = new List<string>();
		var seen = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		foreach ( var (_, info) in world.AllLayers() )
		{
			var p = BundleIndex.NormalizePath( info.DepotPath );
			if ( !p.StartsWith( prefix, StringComparison.OrdinalIgnoreCase ) || !index.TryGet( p, out _ ) || !seen.Add( p ) )
				continue;

			layers.Add( p );
		}

		layers.Sort( StringComparer.OrdinalIgnoreCase );
		var library = new EntityLibrary( p => index.TryGet( p, out var e ) ? e.Bundle.Read( e ) : null );
		var templateCache = new Dictionary<string, TemplateSummary?>( StringComparer.OrdinalIgnoreCase );
		var records = new List<InteractableRecord>();

		foreach ( var path in layers )
		{
			stats.Layers++;
			try
			{
				var bytes = index.Read( path );
				AddLayer( path, bytes, library, templateCache, records, stats );
			}
			catch ( Exception e ) when ( e is InvalidDataException or ArgumentOutOfRangeException or IndexOutOfRangeException or InvalidCastException )
			{
				stats.LayerFailures++;
				if ( stats.FailureMessages.Count < 20 )
					stats.FailureMessages.Add( $"{path}: {e.Message}" );
			}
		}

		return records;
	}

	/// <summary>Serializes interactable records to camelCase JSON.</summary>
	public static string ToJson( IReadOnlyList<InteractableRecord> records, bool indented = false )
		=> JsonSerializer.Serialize( records, indented ? IndentedJsonOptions : JsonOptions );

	static void AddLayer(
		string layerPath,
		byte[] bytes,
		EntityLibrary library,
		Dictionary<string, TemplateSummary?> templateCache,
		List<InteractableRecord> records,
		InteractablesStats stats )
	{
		var layer = W2Layer.Parse( bytes );
		var file = Cr2wFile.Parse( bytes );

		var children = new Dictionary<int, List<int>>();
		for ( var i = 0; i < file.Chunks.Count; i++ )
		{
			var parentId = (int)file.Chunks[i].ParentId;
			if ( parentId == 0 )
				continue;

			if ( !children.TryGetValue( parentId, out var list ) )
				children[parentId] = list = [];
			list.Add( i );
		}

		foreach ( var e in layer.Entities )
		{
			stats.Entities++;
			var templatePath = e.Template is not null ? BundleIndex.NormalizePath( e.Template ) : null;
			var tmpl = templatePath is not null ? GetTemplateSummary( library, templateCache, templatePath ) : null;

			var effectiveClass = ResolveEntityClass( e.TypeName, tmpl );
			var category = ClassifyByEntityClass( e.TypeName )
				?? (tmpl is not null ? ClassifyByEntityClass( tmpl.EntityType ) ?? ClassifyByEntityClass( tmpl.EntityClass ) : null);

			Cr2wStruct? doorCompProps = null;
			Cr2wStruct? lightCompProps = null;
			string? matchedCompName = null;
			List<string>? compTags = null;

			// Inspect direct layer child components for component-based categories or extra metadata.
			if ( children.TryGetValue( e.ChunkIndex + 1, out var childIndices ) )
			{
				foreach ( var ci in childIndices )
				{
					var ct = file.Chunks[ci].TypeName;
					if ( ct is "CDoorComponent" or "CGameplayLightComponent" or "CTriggerAreaComponent" or "CWayPointComponent" )
					{
						var cs = TryRead( file, ci );
						if ( cs is null )
							continue;

						if ( ct == "CDoorComponent" )
						{
							doorCompProps ??= cs;
							category ??= "door";
							matchedCompName ??= Str( cs, "name" );
						}
						else if ( ct == "CGameplayLightComponent" && IsInteractiveGameplayLight( cs ) )
						{
							lightCompProps ??= cs;
							category ??= "campfire";
							matchedCompName ??= Str( cs, "name" );
						}
						else if ( ct == "CTriggerAreaComponent" )
						{
							category ??= "trigger";
							matchedCompName ??= Str( cs, "name" );
							CollectTags( cs, ref compTags );
						}
						else if ( ct == "CWayPointComponent" )
						{
							category ??= "waypoint";
							matchedCompName ??= Str( cs, "name" );
							CollectTags( cs, ref compTags );
						}
					}
				}
			}

			// Fallback to template components when entity class and direct layer components didn't classify it.
			if ( category is null && tmpl is not null )
			{
				if ( tmpl.HasDoorComponent ) category = "door";
				else if ( tmpl.HasInteractiveLight ) category = "campfire";
				else if ( tmpl.HasTriggerComponent ) category = "trigger";
				else if ( tmpl.HasWaypointComponent ) category = "waypoint";

				if ( category is not null )
				{
					matchedCompName ??= tmpl.MatchedComponentName;
					if ( tmpl.ComponentTags.Count > 0 )
					{
						compTags ??= [];
						compTags.AddRange( tmpl.ComponentTags );
					}
				}
			}

			if ( category is null )
				continue;

			var entityProps = TryRead( file, e.ChunkIndex ) ?? new Cr2wStruct( [] );
			var tmplProps = tmpl?.EntityProperties;

			var name = FirstNonEmpty(
				Str( entityProps, "entityName" ),
				Str( tmplProps, "entityName" ),
				matchedCompName,
				templatePath is not null ? Path.GetFileNameWithoutExtension( templatePath ) : null,
				e.Guid );

			var tags = MergeTags( e.Tags, compTags, tmpl?.Tags );
			var extra = BuildExtra( category, effectiveClass, entityProps, tmplProps, doorCompProps, lightCompProps, tmpl );

			var t = e.Transform;
			var record = new InteractableRecord(
				category,
				effectiveClass,
				layerPath,
				templatePath,
				name,
				tags,
				[R( t.X ), R( t.Y ), R( t.Z )],
				[R( t.Pitch ), R( t.Yaw ), R( t.Roll )],
				extra );

			records.Add( record );
			stats.Bump( category );
		}
	}

	static TemplateSummary? GetTemplateSummary(
		EntityLibrary library,
		Dictionary<string, TemplateSummary?> cache,
		string templatePath )
	{
		if ( cache.TryGetValue( templatePath, out var cached ) )
			return cached;

		EntityTemplate? t;
		try
		{
			t = library.Get( templatePath );
		}
		catch ( Exception ex ) when ( ex is InvalidDataException or ArgumentOutOfRangeException or IndexOutOfRangeException )
		{
			cache[templatePath] = null;
			return null;
		}

		if ( t is null )
		{
			cache[templatePath] = null;
			return null;
		}

		var hasDoor = false;
		string? doorAction = null;
		var hasLight = false;
		bool? lightOn = null;
		string? lightAction = null;
		var hasTrigger = false;
		var hasWaypoint = false;
		string? matchedName = null;
		var compTags = new List<string>();

		List<ResolvedPart> parts;
		try
		{
			parts = library.Resolve( templatePath, "*" );
		}
		catch ( Exception ex ) when ( ex is InvalidDataException or ArgumentOutOfRangeException or IndexOutOfRangeException )
		{
			parts = [];
		}

		foreach ( var part in parts )
		{
			var c = part.Component;
			switch ( c.TypeName )
			{
				case "CDoorComponent":
					hasDoor = true;
					doorAction ??= NullIfEmpty( Str( c.Properties, "actionName" ) );
					matchedName ??= NullIfEmpty( c.Name );
					break;
				case "CGameplayLightComponent":
					if ( IsInteractiveGameplayLight( c.Properties ) )
					{
						hasLight = true;
						lightOn ??= OptBool( c.Properties, "isLightOn" );
						lightAction ??= NullIfEmpty( Str( c.Properties, "actionName" ) );
						matchedName ??= NullIfEmpty( c.Name );
					}
					break;
				case "CTriggerAreaComponent":
					hasTrigger = true;
					matchedName ??= NullIfEmpty( c.Name );
					CollectTagsInto( c.Properties, compTags );
					break;
				case "CWayPointComponent":
					hasWaypoint = true;
					matchedName ??= NullIfEmpty( c.Name );
					CollectTagsInto( c.Properties, compTags );
					break;
			}
		}

		var summary = new TemplateSummary
		{
			EntityType = t.EntityType,
			EntityClass = t.EntityClass,
			EntityProperties = t.EntityProperties,
			HasDoorComponent = hasDoor,
			DoorActionName = doorAction,
			HasInteractiveLight = hasLight,
			LightOn = lightOn,
			LightActionName = lightAction,
			HasTriggerComponent = hasTrigger,
			HasWaypointComponent = hasWaypoint,
			MatchedComponentName = matchedName,
		};
		summary.Tags.AddRange( t.Tags );
		summary.ComponentTags.AddRange( compTags );

		cache[templatePath] = summary;
		return summary;
	}

	static string ResolveEntityClass( string layerType, TemplateSummary? tmpl )
	{
		if ( !string.IsNullOrEmpty( layerType ) && !layerType.Equals( "CEntity", StringComparison.OrdinalIgnoreCase ) )
			return layerType;
		if ( tmpl is not null && !string.IsNullOrEmpty( tmpl.EntityType ) && !tmpl.EntityType.Equals( "CEntity", StringComparison.OrdinalIgnoreCase ) )
			return tmpl.EntityType;
		if ( tmpl is not null && !string.IsNullOrEmpty( tmpl.EntityClass ) )
			return tmpl.EntityClass;
		return layerType;
	}

	static string? ClassifyByEntityClass( string? typeName )
	{
		if ( string.IsNullOrEmpty( typeName ) )
			return null;

		if ( SignpostClasses.Contains( typeName ) ) return "signpost";
		if ( NoticeBoardClasses.Contains( typeName ) ) return "noticeboard";
		if ( PlaceOfPowerClasses.Contains( typeName ) ) return "place_of_power";
		if ( DoorClasses.Contains( typeName ) ) return "door";
		if ( HerbClasses.Contains( typeName ) ) return "herb";
		if ( ContainerClasses.Contains( typeName ) ) return "container";
		if ( CampfireClasses.Contains( typeName ) ) return "campfire";
		return null;
	}

	static bool IsInteractiveGameplayLight( Cr2wStruct props )
	{
		if ( OptBool( props, "interactive" ) == false )
			return false;
		if ( OptBool( props, "isCityLight" ) == true )
			return false;
		return true;
	}

	static Dictionary<string, object>? BuildExtra(
		string category,
		string entityClass,
		Cr2wStruct entityProps,
		Cr2wStruct? tmplProps,
		Cr2wStruct? doorCompProps,
		Cr2wStruct? lightCompProps,
		TemplateSummary? tmpl )
	{
		var extra = new Dictionary<string, object>( StringComparer.Ordinal );

		void AddStr( string key, string? val )
		{
			if ( !string.IsNullOrEmpty( val ) )
				extra[key] = val;
		}

		string? PropStr( params string[] names )
		{
			foreach ( var n in names )
			{
				var v = Str( entityProps, n );
				if ( !string.IsNullOrEmpty( v ) ) return v;
			}

			if ( tmplProps is not null )
			{
				foreach ( var n in names )
				{
					var v = Str( tmplProps, n );
					if ( !string.IsNullOrEmpty( v ) ) return v;
				}
			}

			return null;
		}

		bool? PropBool( string name ) => OptBool( entityProps, name ) ?? (tmplProps is not null ? OptBool( tmplProps, name ) : null);

		if ( PropBool( "isEnabled" ) == false )
			extra["isEnabled"] = false;

		switch ( category )
		{
			case "signpost":
				AddStr( "pinTag", PropStr( "mapPinTag", "spotName" ) );
				AddStr( "waypointTag", PropStr( "waypointTag", "teleportWayPointTag" ) );
				AddStr( "groupName", PropStr( "groupName" ) );
				if ( PropBool( "isHubExit" ) == true ) extra["isHubExit"] = true;
				if ( PropBool( "onAreaExit" ) == true ) extra["onAreaExit"] = true;
				break;

			case "container":
				if ( PropBool( "lockedByKey" ) == true ) extra["locked"] = true;
				AddStr( "keyItem", PropStr( "keyItemName" ) );
				AddStr( "lootTable", PropStr( "lootTable", "lootDefinition" ) );
				AddStr( "factOnOpened", PropStr( "factOnContainerOpened" ) );
				if ( PropBool( "disableLooting" ) == true ) extra["disableLooting"] = true;
				if ( PropBool( "disableStealing" ) == true ) extra["disableStealing"] = true;
				break;

			case "door":
				if ( PropBool( "lockedByKey" ) == true ) extra["locked"] = true;
				AddStr( "keyItem", PropStr( "keyItemName" ) );
				if ( PropBool( "initiallyOpened" ) == true ) extra["initiallyOpened"] = true;
				AddStr( "actionName", FirstNonEmpty( Str( doorCompProps, "actionName" ), tmpl?.DoorActionName ) );
				break;

			case "place_of_power":
				extra["kind"] = MonsterNestClasses.Contains( entityClass ) ? "monster_nest" : "place_of_power";
				AddStr( "linkedEncounterTag", PropStr( "linkedEncounterTag" ) );
				AddStr( "factOnFound", PropStr( "factSetAfterFindingNest" ) );
				AddStr( "factOnDestroyed", PropStr( "factSetAfterSuccessfulDestruction" ) );
				break;

			case "campfire":
				var isLightOn = (lightCompProps is not null ? OptBool( lightCompProps, "isLightOn" ) : null) ?? tmpl?.LightOn;
				if ( isLightOn is not null ) extra["isLightOn"] = isLightOn.Value;
				AddStr( "actionName", FirstNonEmpty( Str( lightCompProps, "actionName" ), tmpl?.LightActionName ) );
				break;

			case "noticeboard":
				if ( entityProps.Get<Cr2wArray>( "fluffNotices" ) is { Items.Count: > 0 } notices )
					extra["fluffNoticeCount"] = notices.Items.Count;
				break;
		}

		return extra.Count > 0 ? extra : null;
	}

	static Cr2wStruct? TryRead( Cr2wFile file, int chunkIndex )
	{
		try { return Cr2wReader.ReadChunk( file, file.Chunks[chunkIndex], out _ ); }
		catch ( InvalidDataException ) { return null; }
	}

	static string Str( Cr2wStruct? s, string name ) => s?.Get<Cr2wScalar>( name )?.Text ?? "";

	static bool? OptBool( Cr2wStruct s, string name ) => s.Get<Cr2wScalar>( name ) is { } sc ? sc.Integer != 0 : null;

	static string? NullIfEmpty( string? s ) => string.IsNullOrEmpty( s ) ? null : s;

	static string FirstNonEmpty( params string?[] values )
	{
		foreach ( var v in values )
			if ( !string.IsNullOrEmpty( v ) )
				return v;
		return "";
	}

	static void CollectTags( Cr2wStruct s, ref List<string>? into )
	{
		if ( s.Get<Cr2wArray>( "tags" ) is not { Items.Count: > 0 } arr )
			return;

		foreach ( var item in arr.Items.OfType<Cr2wScalar>() )
			if ( !string.IsNullOrEmpty( item.Text ) )
			{
				into ??= [];
				into.Add( item.Text );
			}
	}

	static void CollectTagsInto( Cr2wStruct s, List<string> into )
	{
		if ( s.Get<Cr2wArray>( "tags" ) is not { Items.Count: > 0 } arr )
			return;

		foreach ( var item in arr.Items.OfType<Cr2wScalar>() )
			if ( !string.IsNullOrEmpty( item.Text ) )
				into.Add( item.Text );
	}

	static List<string> MergeTags( IReadOnlyList<string> a, IReadOnlyList<string>? b, IReadOnlyList<string>? c )
	{
		var result = new List<string>();
		var seen = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		void AddRange( IReadOnlyList<string>? src )
		{
			if ( src is null ) return;
			foreach ( var t in src )
				if ( !string.IsNullOrEmpty( t ) && seen.Add( t ) )
					result.Add( t );
		}

		AddRange( a );
		AddRange( b );
		AddRange( c );
		return result;
	}

	static float R( float v ) => MathF.Round( v, 3 );
}
