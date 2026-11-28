using System.Buffers.Binary;
using System.Text.Json;
using Tw3.Archive;
using Tw3.CR2W;

namespace Tw3.Formats;

/// <summary>
/// One placed light of a world (schema in docs\LIGHTS.md). Positions are given twice: engine inches (<c>x, y, z</c> = RED (y, -x, z) * 39.37) and RED metres.
/// <see cref="Forward"/> and <see cref="Up"/> are unit vectors in engine axes: the image of the light's local +Y axis (the spot direction, inferred) and local +Z axis.
/// Nullable numbers are unknown for that source (a template that leaves the property at a default this decoder does not know, or a field the cooked sector record does not hold).
/// </summary>
public sealed record LightRecord(
	string Kind,
	string Source,
	string Layer,
	string? Template,
	string? Component,
	string EntityType,
	float X, float Y, float Z,
	float RedX, float RedY, float RedZ,
	float[] Forward, float[] Up,
	int[] Color,
	float Radius, float Brightness, float Attenuation,
	float? InnerAngle, float? OuterAngle, float? Softness,
	string ShadowCastingMode, bool CastShadows,
	float? ShadowFadeDistance, float? ShadowFadeRange, float? ShadowBlendFactor,
	float? AutoHideDistance, float? AutoHideRange, int? StreamingDistance,
	float FlickerPositionOffset, float FlickerStrength, float FlickerPeriod,
	bool Enabled, bool? GameplayLightOn, string? GameplayAction,
	string EnvColorGroup, IReadOnlyList<string> LightUsage,
	bool HiddenAtStart, bool BoneAttached,
	string? SectorRaw );

/// <summary>Counts of one light export or survey (per class and source, failures, related non-light classes).</summary>
public sealed class LightStats
{
	public int Layers;
	public int LayerFailures;
	public int Entities;
	public int TemplateEntities;
	public int MissingTemplates;
	public int TemplatesWithLights;
	/// <summary>Light records by "source class" (e.g. "sector CPointLight(type 5)", "template CSpotLightComponent").</summary>
	public Dictionary<string, int> BySourceClass { get; } = [];
	/// <summary>Light-related classes that are not light emitters (dimmers, gameplay light switches, flares) by "source class".</summary>
	public Dictionary<string, int> Related { get; } = [];
	/// <summary>Light records per template path.</summary>
	public Dictionary<string, int> ByTemplate { get; } = new( StringComparer.OrdinalIgnoreCase );
	public List<string> FailureMessages { get; } = [];

	public void Bump( Dictionary<string, int> d, string key, int n = 1 ) => d[key] = d.GetValueOrDefault( key ) + n;
}

/// <summary>
/// The placed light sources of one world, from three places (docs\LIGHTS.md):
/// 1. cooked static lights in the layers' CSectorData: object type 5 (point light, 116 bytes) and type 6 (spot light, 128 bytes); the CPointLightComponent / CSpotLightComponent they were cooked
///    from is not in the layer any more;
/// 2. CPointLightComponent / CSpotLightComponent of the .w2ent templates that layer entities instantiate (torches, candles, campfires, braziers), after include and appearance resolution
///    (<see cref="EntityLibrary.Resolve"/>, first appearance);
/// 3. light components stored in the layer itself (entity child chunks or the entity's streamingDataBuffer); none in White Orchard.
/// No engine dependency; used by the mount (<c>mount://witcher3/data/lights/&lt;world&gt;.json</c>) and by <c>Tw3.Tool light-survey / light-export</c>.
/// </summary>
public static class LightExport
{
	const float MetresToInches = 39.3700787f;

	/// <summary>ELightShadowCastingMode by the byte at sector data offset 100 (values 0..3 seen). The names are the enum's own; their order is ASSUMED to be the declaration order.</summary>
	static readonly string[] ShadowModes = ["LSCM_None", "LSCM_Normal", "LSCM_OnlyDynamic", "LSCM_OnlyStatic"];

	public static bool IsLightClass( string type ) => type is "CPointLightComponent" or "CSpotLightComponent";

	static bool IsRelatedClass( string type ) => type is "CDimmerComponent" or "CGameplayLightComponent" or "CPersistentLightComponent" or "CFlareComponent";

	/// <summary>Builds the light records of one world. <paramref name="prefix"/> is the layer folder (levels/&lt;world&gt;/); layers come from the .w2w's layer tree.</summary>
	public static List<LightRecord> Build( BundleIndex index, string worldPath, string prefix, LightStats stats )
	{
		var world = W2World.Parse( index.Read( worldPath ) );
		var hidden = HiddenGroups( index, world );
		var layers = new List<(string Path, bool Hidden)>();
		var seen = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		foreach ( var (group, info) in world.AllLayers() )
		{
			var p = BundleIndex.NormalizePath( info.DepotPath );
			if ( !p.StartsWith( prefix, StringComparison.OrdinalIgnoreCase ) || !index.TryGet( p, out _ ) || !seen.Add( p ) ) continue;
			layers.Add( (p, IsHidden( group, hidden )) );
		}

		layers.Sort( ( a, b ) => StringComparer.OrdinalIgnoreCase.Compare( a.Path, b.Path ) );
		var library = new EntityLibrary( p => index.TryGet( p, out var e ) ? e.Bundle.Read( e ) : null );
		var records = new List<LightRecord>();
		var templatesWithLights = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		foreach ( var (path, isHidden) in layers )
		{
			stats.Layers++;
			try
			{
				var bytes = index.Read( path );
				AddLayer( path, isHidden, bytes, library, records, stats, templatesWithLights );
			}
			catch ( Exception e ) when ( e is InvalidDataException or ArgumentOutOfRangeException or IndexOutOfRangeException or InvalidCastException )
			{
				stats.LayerFailures++;
				if ( stats.FailureMessages.Count < 20 ) stats.FailureMessages.Add( $"{path}: {e.Message}" );
			}
		}

		stats.TemplatesWithLights += templatesWithLights.Count;
		return records;
	}

	/// <summary>The served JSON text: a camel-cased array of <see cref="LightRecord"/>.</summary>
	public static string ToJson( IReadOnlyList<LightRecord> records, bool indented ) => JsonSerializer.Serialize( records, new JsonSerializerOptions { WriteIndented = indented, PropertyNamingPolicy = JsonNamingPolicy.CamelCase } );

	static void AddLayer( string path, bool isHidden, byte[] bytes, EntityLibrary library, List<LightRecord> records, LightStats stats, HashSet<string> templatesWithLights )
	{
		var layer = W2Layer.Parse( bytes );
		var file = Cr2wFile.Parse( bytes );

		// 1. Cooked sector lights.
		if ( layer.Sector is { } sector )
			foreach ( var o in sector.Objects )
			{
				if ( o.Type == 4 ) stats.Bump( stats.Related, "sector dimmer (type 4)" );
				if ( o.Type is not (5 or 6) ) continue;
				if ( SectorLight( path, isHidden, o ) is { } r )
				{
					records.Add( r );
					stats.Bump( stats.BySourceClass, o.Type == 5 ? "sector point (type 5)" : "sector spot (type 6)" );
				}
				else
					stats.Bump( stats.BySourceClass, $"sector type {o.Type} with unexpected size {o.Data.Length} (skipped)" );
			}

		// 2. Template lights and 3. layer-own light components.
		var children = new Dictionary<int, List<int>>();
		for ( var i = 0; i < file.Chunks.Count; i++ )
			if ( file.Chunks[i].ParentId != 0 )
			{
				if ( !children.TryGetValue( (int)file.Chunks[i].ParentId, out var list ) ) children[(int)file.Chunks[i].ParentId] = list = [];
				list.Add( i );
			}

		foreach ( var e in layer.Entities )
		{
			stats.Entities++;
			var entityMatrix = e.Transform.ToMatrix();
			if ( e.Template is not null )
			{
				stats.TemplateEntities++;
				if ( library.Get( e.Template ) is null )
				{
					stats.MissingTemplates++;
					continue;
				}

				var parts = library.Resolve( e.Template, "*" );
				var gameplay = parts.FirstOrDefault( p => p.Component.TypeName is "CGameplayLightComponent" or "CPersistentLightComponent" )?.Component.Properties;
				foreach ( var part in parts )
				{
					var type = part.Component.TypeName;
					if ( IsRelatedClass( type ) ) stats.Bump( stats.Related, "template " + type );
					if ( !IsLightClass( type ) ) continue;

					var template = BundleIndex.NormalizePath( e.Template );
					records.Add( ComponentLight( "template", path, isHidden, template, e.TypeName, part.Component.Name, type, part.Component.Properties,
						RedTransform.Combine( part.Matrix, entityMatrix ), part.BoneAttached, gameplay ) );
					stats.Bump( stats.BySourceClass, "template " + type );
					stats.Bump( stats.ByTemplate, template );
					templatesWithLights.Add( template );
				}

				continue;
			}

			// Entities without a template: light chunks under the entity, and chunks of its streaming buffer (transforms relative to the entity; attachment chains are not followed).
			var own = new List<(string Type, string Name, Cr2wStruct Props, string Where)>();
			foreach ( var ci in children.GetValueOrDefault( e.ChunkIndex + 1 ) ?? [] )
			{
				var c = file.Chunks[ci];
				if ( IsRelatedClass( c.TypeName ) ) stats.Bump( stats.Related, "layer " + c.TypeName );
				if ( IsLightClass( c.TypeName ) || c.TypeName is "CGameplayLightComponent" or "CPersistentLightComponent" )
				{
					var s = Cr2wReader.ReadChunk( file, c, out _ );
					own.Add( (c.TypeName, s.Get<Cr2wScalar>( "name" )?.Text ?? "", s, "layer") );
				}
			}

			var entity = Cr2wReader.ReadChunk( file, file.Chunks[e.ChunkIndex], out _ );
			if ( entity.Get<Cr2wBlob>( "streamingDataBuffer" ) is { Bytes.Length: > 0 } blob && Cr2wFile.IsCr2w( blob.Bytes ) )
			{
				var emb = Cr2wFile.Parse( blob.Bytes );
				foreach ( var c in emb.Chunks )
				{
					if ( IsRelatedClass( c.TypeName ) ) stats.Bump( stats.Related, "layer streamed " + c.TypeName );
					if ( IsLightClass( c.TypeName ) || c.TypeName is "CGameplayLightComponent" or "CPersistentLightComponent" )
					{
						var s = Cr2wReader.ReadChunk( emb, c, out _ );
						own.Add( (c.TypeName, s.Get<Cr2wScalar>( "name" )?.Text ?? "", s, "layer streamed") );
					}
				}
			}

			var ownGameplay = own.FirstOrDefault( x => !IsLightClass( x.Type ) ).Props;
			foreach ( var (type, name, props, where) in own.Where( x => IsLightClass( x.Type ) ) )
			{
				records.Add( ComponentLight( "layer", path, isHidden, null, e.TypeName, name, type, props, RedTransform.Combine( RedTransform.Read( props ).ToMatrix(), entityMatrix ), false, ownGameplay ) );
				stats.Bump( stats.BySourceClass, where + " " + type );
			}
		}
	}

	/// <summary>
	/// A cooked sector light (data layout verified on all 3,450 type 5/6 objects of the install, field meanings partly inferred; docs\LIGHTS.md):
	/// 0..35 3x3 matrix (rows = images of local X, Y, Z, scale folded in), 36..47 translation, 48..51 flags (u32, also present on mesh objects; meaning unknown), 52..55 id (unknown),
	/// 56..59 colour R, G, B, A bytes, 60 radius, 64 brightness, 68 attenuation, 72 shadowFadeDistance (inferred), 76 autoHideRange (inferred), 80 shadowFadeRange (inferred),
	/// 84 shadowBlendFactor (inferred), 88 / 92 / 96 flicker positionOffset / strength / period, 100 shadow casting mode byte, 101 shadow face mask (0x3F on every point light, 0 on spots),
	/// 102 env colour group index (raw), 105 usage mask byte (raw), 108 u32 0, 112 float 1.0; type 6 adds 116 innerAngle, 120 outerAngle, 124 softness.
	/// The object row's Param (u16) is kept as <see cref="LightRecord.StreamingDistance"/>; it is never below the radius.
	/// </summary>
	static LightRecord? SectorLight( string layer, bool isHidden, SectorObject o )
	{
		var d = o.Data;
		if ( (o.Type == 5 && d.Length != 116) || (o.Type == 6 && d.Length != 128) )
			return null;

		float F( int at ) => BinaryPrimitives.ReadSingleLittleEndian( d.AsSpan( at ) );
		var (x, y, z) = o.Translation;
		var m = o.Matrix3();
		var shadowByte = d[100];
		var shadowMode = shadowByte < ShadowModes.Length ? ShadowModes[shadowByte] : $"LSCM#{shadowByte}";
		var raw = Convert.ToHexString( d, 48, 8 ) + " " + Convert.ToHexString( d, 100, 8 );
		var spot = o.Type == 6;
		return new LightRecord(
			spot ? "spot" : "point", "sector", layer, null, null, "",
			R( y * MetresToInches ), R( -x * MetresToInches ), R( z * MetresToInches ), R( x ), R( y ), R( z ),
			EngineAxis( m, 1 ), EngineAxis( m, 2 ),
			[d[56], d[57], d[58]],
			F( 60 ), F( 64 ), F( 68 ),
			spot ? F( 116 ) : null, spot ? F( 120 ) : null, spot ? F( 124 ) : null,
			shadowMode, shadowByte != 0,
			F( 72 ), F( 80 ), F( 84 ),
			null, F( 76 ), o.Param,
			F( 88 ), F( 92 ), F( 96 ),
			true, null, null,
			$"ECG#{d[102]}", [$"LUM#0x{d[105]:X2}"],
			isHidden, false, raw );
	}

	/// <summary>
	/// A light from a component's properties. A property the file leaves out has the class default; the defaults used here are INFERRED from the whole install (docs\LIGHTS.md):
	/// values never written explicitly in any of the 1,075 light components of the 24,097 templates, which are also the most common cooked sector values
	/// (isEnabled true, radius 5, brightness 1, attenuation 1, colour white, shadowCastingMode LSCM_None, shadowBlendFactor 1, flicker 0 / 0 / 0.2, innerAngle 30, outerAngle 45, softness 2,
	/// envColorGroup ECG_Default). shadowFadeDistance, shadowFadeRange, autoHideDistance and autoHideRange have no known default and are null when absent.
	/// </summary>
	static LightRecord ComponentLight( string source, string layer, bool isHidden, string? template, string entityType, string name, string type, Cr2wStruct p, float[] world, bool boneAttached, Cr2wStruct? gameplay )
	{
		float? Opt( string prop ) => p.Get<Cr2wScalar>( prop ) is { } s ? (float)s.Real : null;
		float Num( string prop, float fallback ) => Opt( prop ) ?? fallback;
		var color = p.Get<Cr2wStruct>( "color" );
		int Channel( string c ) => (int)(color?.Get<Cr2wScalar>( c )?.Integer ?? 255);
		var flicker = p.Get<Cr2wStruct>( "lightFlickering" );
		float Flick( string f, float fallback ) => flicker?.Get<Cr2wScalar>( f ) is { } s ? (float)s.Real : fallback;
		var shadowMode = p.Get<Cr2wScalar>( "shadowCastingMode" )?.Text ?? "LSCM_None";
		var usage = p.Get<Cr2wArray>( "lightUsageMask" )?.Items.OfType<Cr2wScalar>().Select( s => s.Text ?? "" ).Where( s => s.Length > 0 ).ToList() ?? [];
		var spot = type == "CSpotLightComponent";
		bool? lightOn = gameplay is null ? null : gameplay.Get<Cr2wScalar>( "isLightOn" ) is { } on ? on.Integer != 0 : false;
		return new LightRecord(
			spot ? "spot" : "point", source, layer, template, name, entityType,
			R( world[10] * MetresToInches ), R( -world[9] * MetresToInches ), R( world[11] * MetresToInches ), R( world[9] ), R( world[10] ), R( world[11] ),
			EngineAxis( world, 1 ), EngineAxis( world, 2 ),
			[Channel( "Red" ), Channel( "Green" ), Channel( "Blue" )],
			Num( "radius", 5 ), Num( "brightness", 1 ), Num( "attenuation", 1 ),
			spot ? Num( "innerAngle", 30 ) : null, spot ? Num( "outerAngle", 45 ) : null, spot ? Num( "softness", 2 ) : null,
			shadowMode, shadowMode != "LSCM_None",
			Opt( "shadowFadeDistance" ), Opt( "shadowFadeRange" ), Num( "shadowBlendFactor", 1 ),
			Opt( "autoHideDistance" ), Opt( "autoHideRange" ), null,
			Flick( "positionOffset", 0 ), Flick( "flickerStrength", 0 ), Flick( "flickerPeriod", 0.2f ),
			p.Get<Cr2wScalar>( "isEnabled" ) is not { Integer: 0 }, lightOn, gameplay?.Get<Cr2wScalar>( "actionName" )?.Text,
			p.Get<Cr2wScalar>( "envColorGroup" )?.Text ?? "ECG_Default", usage,
			isHidden, boneAttached, null );
	}

	/// <summary>Row <paramref name="row"/> of a RED matrix (12 or 9 floats), normalised and converted to engine axes (y, -x, z); rounded to 4 decimals.</summary>
	static float[] EngineAxis( float[] m, int row )
	{
		var (ax, ay, az) = (m[row * 3], m[row * 3 + 1], m[row * 3 + 2]);
		var len = MathF.Sqrt( ax * ax + ay * ay + az * az );
		if ( len < 1e-6f )
			return row == 2 ? [0, 0, 1] : [1, 0, 0];
		return [MathF.Round( ay / len, 4 ), MathF.Round( -ax / len, 4 ), MathF.Round( az / len, 4 )];
	}

	static float R( float v ) => MathF.Round( v, 3 );

	/// <summary>The group paths of the world's initially hidden list ("world\...", lower case), the same rule as the mount's placement loader.</summary>
	static HashSet<string> HiddenGroups( BundleIndex index, W2World world )
	{
		var set = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		if ( world.InitiallyHiddenGroups is { } csv && index.TryGet( csv, out var entry ) )
			foreach ( var line in System.Text.Encoding.Latin1.GetString( entry.Bundle.Read( entry ) ).Split( '\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries ).Skip( 1 ) )
				set.Add( line );
		return set;
	}

	static bool IsHidden( W2LayerGroup group, HashSet<string> hidden )
	{
		if ( hidden.Count == 0 )
			return false;
		for ( var g = group; g is not null; g = g.Parent )
			if ( hidden.Contains( "world" + (g.Parent is null ? "" : "\\" + g.Path) ) )
				return true;
		return false;
	}
}
