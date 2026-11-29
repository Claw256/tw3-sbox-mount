using System.Buffers.Binary;
using Tw3.Archive;
using Tw3.CR2W;

namespace Tw3.Formats;

/// <summary>Combat hit-window metadata extracted from a <c>CPreAttackEvent</c> (<c>CPreAttackEventData</c>) or <c>CExtAnimAttackEvent</c>.</summary>
public sealed class AnimEventHitWindow
{
	public string? AttackName { get; init; }
	public string? RangeName { get; init; }
	public string? WeaponSlot { get; init; }
	public string? SoundAttackType { get; init; }
	public int? HitReactionType { get; init; }
	public int? SwingType { get; init; }
	public int? SwingDir { get; init; }
	public bool? CanBeParried { get; init; }
	public bool? CanBeDodged { get; init; }
	public bool? CanBeDodgedWithRoll { get; init; }
	public string? HitFx { get; init; }
	public string? HitBackFx { get; init; }
	public string? HitParriedFx { get; init; }
}

/// <summary>Slide / location-adjustment parameters extracted from <c>CExpSlideEvent</c> or <c>CExtAnimLocationAdjustmentEvent</c>.</summary>
public sealed class AnimEventSlideTarget
{
	public bool? Translation { get; init; }
	public bool? Rotation { get; init; }
	public bool? ToCollision { get; init; }
	public float? Speed { get; init; }
	public float? DecelDist { get; init; }
}

/// <summary>Enum payload extracted from <c>CEASEnumEvent</c> (<c>SEnumVariant</c>).</summary>
public sealed class AnimEventEnumVariant
{
	public required string EnumType { get; init; }
	public int EnumValue { get; init; }
}

/// <summary>One decoded animation event (<c>CExtAnimEvent</c> or subclass) from a <c>.w2animev</c> or <c>.w2anims</c> file.</summary>
public sealed class AnimEventEntry
{
	public required string AnimationName { get; init; }
	public required string EventName { get; init; }
	public required string EventType { get; init; }
	public float StartTime { get; init; }
	public float Duration { get; init; }
	public string? SoundEventName { get; init; }
	public string? Bone { get; init; }
	public float? MaxDistance { get; init; }
	public string[]? SwitchesToUpdate { get; init; }
	public string[]? ParametersToUpdate { get; init; }
	public string? EffectName { get; init; }
	public string? Action { get; init; }
	public string? EventToBeRaisedName { get; init; }
	public string? Category { get; init; }
	public string? EquipSlot { get; init; }
	public string? HoldSlot { get; init; }
	public string? ItemSlot { get; init; }
	public string? ItemNameOptional { get; init; }
	public bool? ReportToScript { get; init; }
	public bool? AlwaysFiresEnd { get; init; }
	public bool? Fx { get; init; }
	public bool? VfxFootstep { get; init; }
	public bool? VfxKickup { get; init; }
	public float? SlopeAngle { get; init; }
	public AnimEventHitWindow? HitWindow { get; init; }
	public AnimEventSlideTarget? SlideTarget { get; init; }
	public AnimEventEnumVariant? EnumVariant { get; init; }
}

/// <summary>
/// Decoded animation events from a cooked <c>.w2animev</c> (<c>CExtAnimEventsFile</c>) or <c>.w2anims</c> (<c>CSkeletalAnimationSet</c>).
/// In REDengine 3, events are stored in a custom trailing binary array after the CR2W properties of <c>CExtAnimEventsFile</c> and
/// <c>CSkeletalAnimationSetEntry</c>: <c>u32 count</c>, followed by <c>count</c> records of <c>u32 recordSize</c> (inclusive),
/// <c>u16 typeNameIdx</c>, and a standard CR2W property list starting with its leading zero byte.
/// </summary>
public sealed class W2AnimEvents
{
	public string? RequiredSfxTag { get; }
	public IReadOnlyList<string> ExternalEventFiles { get; }
	public IReadOnlyList<AnimEventEntry> Events { get; }
	public IReadOnlyDictionary<string, IReadOnlyList<AnimEventEntry>> ByAnimation { get; }

	W2AnimEvents(
		string? requiredSfxTag,
		IReadOnlyList<string> externalEventFiles,
		IReadOnlyList<AnimEventEntry> events,
		IReadOnlyDictionary<string, IReadOnlyList<AnimEventEntry>> byAnimation )
	{
		RequiredSfxTag = requiredSfxTag;
		ExternalEventFiles = externalEventFiles;
		Events = events;
		ByAnimation = byAnimation;
	}

	/// <summary>Parses every animation event from a <c>.w2animev</c> or <c>.w2anims</c> CR2W file and groups them by animation clip name.</summary>
	public static W2AnimEvents Parse( byte[] data )
	{
		var file = Cr2wFile.Parse( data );
		string? requiredSfxTag = null;
		var externalFiles = new List<string>();
		var events = new List<AnimEventEntry>();

		for ( var i = 0; i < file.Chunks.Count; i++ )
		{
			var chunk = file.Chunks[i];
			var chunkEnd = chunk.DataOffset + chunk.DataSize;

			if ( chunk.TypeName == "CExtAnimEventsFile" )
			{
				var st = Cr2wReader.ReadChunk( file, chunk, out var endOffset );
				requiredSfxTag ??= Text( st, "requiredSfxTag" );
				ReadTrailingEventStream( file, endOffset, chunkEnd, events );
			}
			else if ( chunk.TypeName == "CSkeletalAnimationSet" )
			{
				var st = Cr2wReader.ReadChunk( file, chunk, out _ );
				if ( st.Get<Cr2wArray>( "extAnimEvents" ) is { } extArray )
				{
					foreach ( var item in extArray.Items )
					{
						if ( item is Cr2wScalar { Integer: < 0 and var handle } )
						{
							var importIndex = (int)(-handle - 1);
							if ( importIndex >= 0 && importIndex < file.Imports.Count )
							{
								var path = BundleIndex.NormalizePath( file.Imports[importIndex].Path );
								if ( !string.IsNullOrEmpty( path ) && !externalFiles.Contains( path, StringComparer.OrdinalIgnoreCase ) )
									externalFiles.Add( path );
							}
						}
					}
				}
			}
			else if ( chunk.TypeName == "CSkeletalAnimationSetEntry" )
			{
				Cr2wReader.ReadChunk( file, chunk, out var endOffset );
				ReadTrailingEventStream( file, endOffset, chunkEnd, events );
			}
			else if ( chunk.TypeName.StartsWith( "CExtAnim", StringComparison.Ordinal ) || chunk.TypeName == "CPreAttackEvent" )
			{
				var st = Cr2wReader.ReadChunk( file, chunk, out _ );
				events.Add( DecodeEvent( chunk.TypeName, st ) );
			}
		}

		return FromEvents( requiredSfxTag, externalFiles, events );
	}

	/// <summary>Merges multiple parsed <see cref="W2AnimEvents"/> instances (e.g. a <c>.w2anims</c> and its referenced <c>.w2animev</c> files).</summary>
	public static W2AnimEvents Merge( IEnumerable<W2AnimEvents> sources )
	{
		string? requiredSfxTag = null;
		var externalFiles = new List<string>();
		var events = new List<AnimEventEntry>();

		foreach ( var src in sources )
		{
			requiredSfxTag ??= src.RequiredSfxTag;
			foreach ( var ext in src.ExternalEventFiles )
			{
				if ( !externalFiles.Contains( ext, StringComparer.OrdinalIgnoreCase ) )
					externalFiles.Add( ext );
			}

			events.AddRange( src.Events );
		}

		return FromEvents( requiredSfxTag, externalFiles, events );
	}

	static W2AnimEvents FromEvents( string? requiredSfxTag, List<string> externalFiles, List<AnimEventEntry> events )
	{
		var grouped = new Dictionary<string, List<AnimEventEntry>>( StringComparer.OrdinalIgnoreCase );
		foreach ( var ev in events )
		{
			var key = ev.AnimationName;
			if ( !grouped.TryGetValue( key, out var list ) )
			{
				list = [];
				grouped[key] = list;
			}

			list.Add( ev );
		}

		var byAnimation = new Dictionary<string, IReadOnlyList<AnimEventEntry>>( grouped.Count, StringComparer.OrdinalIgnoreCase );
		foreach ( var (key, list) in grouped )
		{
			list.Sort( static ( a, b ) => a.StartTime.CompareTo( b.StartTime ) );
			byAnimation[key] = list;
		}

		return new W2AnimEvents( requiredSfxTag, externalFiles, events, byAnimation );
	}

	static void ReadTrailingEventStream( Cr2wFile file, int startOffset, int chunkEnd, List<AnimEventEntry> output )
	{
		if ( startOffset < 0 || startOffset + 4 > chunkEnd || chunkEnd > file.Data.Length )
			return;

		var span = file.Data.AsSpan();
		var count = BinaryPrimitives.ReadUInt32LittleEndian( span[startOffset..] );
		var pos = startOffset + 4;

		for ( uint i = 0; i < count; i++ )
		{
			if ( pos + 6 > chunkEnd )
				break;

			var recordSize = (int)BinaryPrimitives.ReadUInt32LittleEndian( span[pos..] );
			var typeIdx = BinaryPrimitives.ReadUInt16LittleEndian( span[(pos + 4)..] );
			if ( recordSize < 6 || pos + recordSize > chunkEnd )
				break;

			var typeName = typeIdx < file.Names.Count ? file.Names[typeIdx] : $"UnknownEvent_{typeIdx}";
			var synthetic = new Cr2wChunk( typeName, 0, 0, pos + 6, recordSize - 6 );
			var st = Cr2wReader.ReadChunk( file, synthetic, out _ );
			output.Add( DecodeEvent( typeName, st ) );

			pos += recordSize;
		}
	}

	static AnimEventEntry DecodeEvent( string eventType, Cr2wStruct st )
	{
		var animationName = Text( st, "animationName" ) ?? "";
		var eventName = Text( st, "eventName" ) ?? "";
		var startTime = Float( st, "startTime" ) ?? 0f;
		var duration = Float( st, "duration" ) ?? 0f;

		AnimEventHitWindow? hitWindow = null;
		if ( st.Get<Cr2wStruct>( "data" ) is { } preAttackData )
		{
			hitWindow = new AnimEventHitWindow
			{
				AttackName = Text( preAttackData, "attackName" ),
				RangeName = Text( preAttackData, "rangeName" ),
				WeaponSlot = Text( preAttackData, "weaponSlot" ),
				SoundAttackType = Text( preAttackData, "soundAttackType" ),
				HitReactionType = Int( preAttackData, "hitReactionType" ),
				SwingType = Int( preAttackData, "swingType" ),
				SwingDir = Int( preAttackData, "swingDir" ),
				CanBeParried = Bool( preAttackData, "canBeParried" ),
				CanBeDodged = Bool( preAttackData, "canBeDodged" ),
				CanBeDodgedWithRoll = Bool( preAttackData, "canBeDodgedWithRoll" ),
				HitFx = Text( preAttackData, "hitFX" ),
				HitBackFx = Text( preAttackData, "hitBackFX" ),
				HitParriedFx = Text( preAttackData, "hitParriedFX" ),
			};
		}
		else if ( Text( st, "soundAttackType" ) is { } sat )
		{
			hitWindow = new AnimEventHitWindow { SoundAttackType = sat };
		}

		var translation = Bool( st, "translation" );
		var rotation = Bool( st, "rotation" );
		var toCollision = Bool( st, "toCollision" );
		var speed = Float( st, "speed" );
		var decelDist = Float( st, "decelDist" );
		AnimEventSlideTarget? slideTarget = null;
		if ( translation.HasValue || rotation.HasValue || toCollision.HasValue || speed.HasValue || decelDist.HasValue )
		{
			slideTarget = new AnimEventSlideTarget
			{
				Translation = translation,
				Rotation = rotation,
				ToCollision = toCollision,
				Speed = speed,
				DecelDist = decelDist,
			};
		}

		AnimEventEnumVariant? enumVariant = null;
		if ( st.Get<Cr2wStruct>( "enumVariant" ) is { } evStruct )
		{
			var enumType = Text( evStruct, "enumType" );
			if ( !string.IsNullOrEmpty( enumType ) )
			{
				enumVariant = new AnimEventEnumVariant
				{
					EnumType = enumType,
					EnumValue = Int( evStruct, "enumValue" ) ?? 0,
				};
			}
		}

		return new AnimEventEntry
		{
			AnimationName = animationName,
			EventName = eventName,
			EventType = eventType,
			StartTime = startTime,
			Duration = duration,
			SoundEventName = Text( st, "soundEventName" ),
			Bone = Text( st, "bone" ),
			MaxDistance = Float( st, "maxDistance" ),
			SwitchesToUpdate = StringArray( st, "switchesToUpdate" ),
			ParametersToUpdate = StringArray( st, "parametersToUpdate" ),
			EffectName = Text( st, "effectName" ),
			Action = Text( st, "action" ),
			EventToBeRaisedName = Text( st, "eventToBeRaisedName" ),
			Category = Text( st, "category" ),
			EquipSlot = Text( st, "equipSlot" ),
			HoldSlot = Text( st, "holdSlot" ),
			ItemSlot = Text( st, "itemSlot" ),
			ItemNameOptional = Text( st, "itemName_optional" ),
			ReportToScript = Bool( st, "reportToScript" ),
			AlwaysFiresEnd = Bool( st, "alwaysFiresEnd" ),
			Fx = Bool( st, "fx" ),
			VfxFootstep = Bool( st, "vfxFootstep" ),
			VfxKickup = Bool( st, "vfxKickup" ),
			SlopeAngle = Float( st, "slopeAngle" ),
			HitWindow = hitWindow,
			SlideTarget = slideTarget,
			EnumVariant = enumVariant,
		};
	}

	static string? Text( Cr2wStruct st, string name )
	{
		if ( st.Get( name ) is not Cr2wScalar scalar )
			return null;
		return string.IsNullOrEmpty( scalar.Text ) ? null : scalar.Text;
	}

	static float? Float( Cr2wStruct st, string name )
		=> st.Get( name ) is Cr2wScalar scalar ? (float)scalar.Real : null;

	static int? Int( Cr2wStruct st, string name )
		=> st.Get( name ) is Cr2wScalar scalar ? (int)scalar.Integer : null;

	static bool? Bool( Cr2wStruct st, string name )
		=> st.Get( name ) is Cr2wScalar scalar ? scalar.Integer != 0 : null;

	static string[]? StringArray( Cr2wStruct st, string name )
	{
		if ( st.Get<Cr2wArray>( name ) is not { } arr || arr.Items.Count == 0 )
			return null;

		var result = new List<string>( arr.Items.Count );
		foreach ( var item in arr.Items )
		{
			if ( item is Cr2wScalar { Text: { Length: > 0 } text } )
				result.Add( text );
		}

		return result.Count > 0 ? result.ToArray() : null;
	}
}
