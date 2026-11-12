using System.Buffers.Binary;
using Tw3.CR2W;

namespace Tw3.Formats;

/// <summary>A named attachment point of an entity template (EntitySlot): a transform relative to a component, or to a bone of that component's skeleton when <see cref="BoneName"/> is set.</summary>
public sealed record EntitySlot( string Name, string ComponentName, string BoneName, RedTransform Transform, bool WasIncluded );

/// <summary>An SEntityTemplateOverride: this template redefines the listed properties of the component <see cref="ComponentName"/> that an included template declares.</summary>
public sealed record EntityOverride( string ComponentName, string ClassName, IReadOnlyList<string> Properties );

/// <summary>
/// A CEntityAppearance: a named set of templates (<see cref="IncludedTemplates"/>, .w2ent depot paths; heads, torsos, hair and so on) whose components are added to the entity when the appearance is applied.
/// <see cref="WasIncluded"/> marks entries this template copied from one of its included templates.
/// </summary>
public sealed record EntityAppearance( string Name, IReadOnlyList<string> IncludedTemplates, IReadOnlyList<string> CollapsedComponents, string VoiceTag, bool UsesRobe, bool WasIncluded );

/// <summary>An SEntityTemplateColoringEntry: colour shifts (hue, saturation, luminance) for one component under one appearance.</summary>
public sealed record EntityColoring( string Appearance, string ComponentName, ColorShift? Shift1, ColorShift? Shift2 );

/// <summary>A CColorShift; absent fields are zero.</summary>
public readonly record struct ColorShift( int Hue, int Saturation, int Luminance );

/// <summary>
/// An attachment between two nodes of an entity (CHardAttachment, CMeshSkinningAttachment, CAnimatedAttachment, ...). <see cref="ParentChunk"/> and <see cref="ChildChunk"/> are chunk indices in the same scope
/// (the template file or the entity's streaming buffer, see <see cref="EntityComponent.Streamed"/>), -1 when the pointer is empty.
/// </summary>
public sealed class EntityAttachment
{
	public string TypeName { get; init; } = "";
	public int ChunkIndex { get; init; }
	public bool Streamed { get; init; }
	public int ParentChunk { get; init; } = -1;
	public int ChildChunk { get; init; } = -1;
	/// <summary>The parentSlotName property (a slot of the parent: an EntitySlot name or a bone), empty when absent.</summary>
	public string ParentSlotName { get; init; } = "";
	/// <summary>Type of the slot object the attachment points at (CSkeletonBoneSlot, ...), empty when none.</summary>
	public string SlotType { get; init; } = "";
	/// <summary>boneIndex of a CSkeletonBoneSlot, -1 otherwise.</summary>
	public int BoneIndex { get; init; } = -1;
	/// <summary>The relativeTransform of a CHardAttachment (152 in all templates), null when absent.</summary>
	public RedTransform? Relative { get; init; }
}

/// <summary>A resource handle property of a component (property name and depot path).</summary>
public sealed record ComponentResource( string Property, string Path );

/// <summary>
/// One component (a CComponent subclass chunk) of an entity template: a child chunk of the entity chunk, or a chunk of the entity's streamingDataBuffer (an embedded CR2W, <see cref="Streamed"/>).
/// Its <see cref="Local"/> transform is relative to the node its <see cref="TransformParentChunk"/> attachment points at (the entity when there is none).
/// </summary>
public sealed class EntityComponent
{
	public int ChunkIndex { get; init; }
	public bool Streamed { get; init; }
	public string TypeName { get; init; } = "";
	public string Name { get; init; } = "";
	public string Guid { get; init; } = "";
	public RedTransform Local { get; init; } = RedTransform.Identity;
	public bool HasTransform { get; init; }
	/// <summary>Chunk index (same scope) of the attachment in the transformParent property, -1 when none.</summary>
	public int TransformParentChunk { get; init; } = -1;
	/// <summary>Depot path of the mesh (property "mesh": CMeshComponent, CStaticMeshComponent, CRigidMeshComponent, CBgMeshComponent, CMergedMeshComponent), null for other components.</summary>
	public string? Mesh { get; init; }
	/// <summary>Every resource handle property of the component (mesh, resource, particleSystem, diffuseTexture, ...).</summary>
	public List<ComponentResource> Resources { get; } = [];
	public List<string> DrawableFlags { get; } = [];
	public Cr2wStruct Properties { get; init; } = new( [] );
	/// <summary>The streamed component could not be read (older embedded CR2W versions).</summary>
	public bool Unreadable { get; init; }

	public bool IsMeshComponent => Mesh is not null;
}

/// <summary>An attachment recorded in a CAppearanceComponent (SAppearanceAttachment): which component of the base entity (parent) a component of the appearance's templates (child) is attached to, and with what kind of attachment.</summary>
public sealed record AppearanceAttachment( string ParentClass, string ParentName, string ChildClass, string ChildName, string AttachmentClass, Cr2wStruct? Attachment );

/// <summary>An SStreamedAttachment of the template: an attachment between two named components stored as an embedded CR2W (<see cref="AttachmentClass"/> is the class of its first chunk).</summary>
public sealed record StreamedAttachment( string ParentClass, string ParentName, string ChildClass, string ChildName, string AttachmentClass, int ByteCount, uint EmbeddedVersion );

/// <summary>
/// A decoded entity template (.w2ent, CR2W). Chunk 0 is the CEntityTemplate (includes, overrides, appearances, slots, template params, coloring, ...), chunk "entityObject" the CEntity
/// (or subclass) with the entity's own properties, its component chunks (parent id = entity chunk id) and attachment chunks; further components live in the entity's streamingDataBuffer (embedded CR2W,
/// own import table). Verified over all 24,098 files by <c>Tw3.Tool entity-sweep</c>. The chunk list after the entity is also stored a second time, as the template's flatCompiledData CR2W; that copy is ignored.
/// </summary>
public sealed class EntityTemplate
{
	public string Path { get; set; } = "";
	public uint Version { get; init; }
	public string EntityClass { get; init; } = "";
	/// <summary>Class of the entity chunk (CEntity, CNewNPC, CItemEntity, W3Herb, ...).</summary>
	public string EntityType { get; init; } = "";
	public List<string> Includes { get; } = [];
	public List<EntityOverride> Overrides { get; } = [];
	public List<EntityAppearance> Appearances { get; } = [];
	public List<string> UsedAppearances { get; } = [];
	public List<EntitySlot> Slots { get; } = [];
	public List<EntityColoring> Coloring { get; } = [];
	public List<StreamedAttachment> StreamedAttachments { get; } = [];
	/// <summary>Class names of the templateParams chunks (CAnimAnimsetsParam, CCharacterStatsParam, ...), not decoded further.</summary>
	public List<string> ParamTypes { get; } = [];
	public List<string> Tags { get; } = [];
	public byte StreamingDistance { get; init; }
	public Cr2wStruct EntityProperties { get; init; } = new( [] );
	public List<EntityComponent> Components { get; } = [];
	public List<EntityAttachment> Attachments { get; } = [];
	/// <summary>Per appearance name: the attachments of its CAppearanceComponent (SAppearanceAttachments).</summary>
	public List<(string Appearance, List<AppearanceAttachment> Attachments)> AppearanceAttachments { get; } = [];
	/// <summary>The streamingDataBuffer is not a CR2W this reader takes; its components are missing.</summary>
	public bool StreamUnreadable { get; private set; }
	public int StreamedComponentCount => Components.Count( c => c.Streamed );

	static readonly string[] SoftTypes = ["handle:", "soft:"];

	public static EntityTemplate Parse( byte[] data )
	{
		var file = Cr2wFile.Parse( data );
		var chunks = file.Chunks;
		if ( chunks.Count == 0 || chunks[0].TypeName != "CEntityTemplate" )
			throw new InvalidDataException( "chunk 0 is not a CEntityTemplate" );

		var t = Cr2wReader.ReadChunk( file, chunks[0], out _ );
		var entityId = t.Get<Cr2wScalar>( "entityObject" )?.Integer ?? 0;
		if ( entityId <= 0 || entityId > chunks.Count )
			throw new InvalidDataException( "entityObject does not point at a chunk" );

		var entityChunk = chunks[(int)entityId - 1];
		var e = Cr2wReader.ReadChunk( file, entityChunk, out _ );
		var template = new EntityTemplate
		{
			Version = file.Version,
			EntityClass = t.Get<Cr2wScalar>( "entityClass" )?.Text ?? "",
			EntityType = entityChunk.TypeName,
			StreamingDistance = (byte)(e.Get<Cr2wScalar>( "streamingDistance" )?.Integer ?? 0),
			EntityProperties = e,
		};

		foreach ( var tag in e.Get<Cr2wArray>( "tags" )?.Items.OfType<Cr2wScalar>() ?? [] )
			template.Tags.Add( tag.Text ?? "" );

		foreach ( var h in t.Get<Cr2wArray>( "includes" )?.Items ?? [] )
			if ( HandlePath( file, h ) is { } p )
				template.Includes.Add( p );

		foreach ( var s in Structs( t, "overrides" ) )
			template.Overrides.Add( new EntityOverride( Text( s, "componentName" ), Text( s, "className" ), Names( s, "overriddenProperties" ) ) );

		foreach ( var s in Structs( t, "appearances" ) )
		{
			var included = new List<string>();
			foreach ( var h in s.Get<Cr2wArray>( "includedTemplates" )?.Items ?? [] )
				if ( HandlePath( file, h ) is { } p )
					included.Add( p );
			template.Appearances.Add( new EntityAppearance( Text( s, "name" ), included, Names( s, "collapsedComponents" ), Text( s, "voicetag" ), Flag( s, "usesRobe" ), Flag( s, "wasIncluded" ) ) );
		}

		template.UsedAppearances.AddRange( Names( t, "usedAppearances" ) );

		foreach ( var s in Structs( t, "slots" ) )
			template.Slots.Add( new EntitySlot( Text( s, "name" ), Text( s, "componentName" ), Text( s, "boneName" ), RedTransformOf( s ), Flag( s, "wasIncluded" ) ) );

		foreach ( var s in Structs( t, "coloringEntries" ) )
			template.Coloring.Add( new EntityColoring( Text( s, "appearance" ), Text( s, "componentName" ), Shift( s.Get<Cr2wStruct>( "colorShift1" ) ), Shift( s.Get<Cr2wStruct>( "colorShift2" ) ) ) );

		foreach ( var s in Structs( t, "streamedAttachments" ) )
		{
			var bytes = s.Get<Cr2wArray>( "data" )?.Items.OfType<Cr2wScalar>().Select( x => (byte)x.Integer ).ToArray() ?? [];
			var cls = "";
			var embeddedVersion = bytes.Length >= 8 ? BinaryPrimitives.ReadUInt32LittleEndian( bytes.AsSpan( 4 ) ) : 0;
			if ( TryParse( bytes ) is { Chunks.Count: > 0 } emb )
				cls = emb.Chunks[0].TypeName;

			template.StreamedAttachments.Add( new StreamedAttachment( Text( s, "parentClass" ), Text( s, "parentName" ), Text( s, "childClass" ), Text( s, "childName" ), cls, bytes.Length, embeddedVersion ) );
		}

		foreach ( var p in t.Get<Cr2wArray>( "templateParams" )?.Items.OfType<Cr2wScalar>() ?? [] )
			if ( p.Integer > 0 && p.Integer <= chunks.Count )
				template.ParamTypes.Add( chunks[(int)p.Integer - 1].TypeName );

		template.ReadScope( file, false, entityId );
		if ( e.Get<Cr2wBlob>( "streamingDataBuffer" ) is { Bytes.Length: > 0 } blob )
		{
			if ( TryParse( blob.Bytes ) is { } streamFile )
				template.ReadScope( streamFile, true, 0 );
			else
				template.StreamUnreadable = true;
		}

		return template;
	}

	/// <summary>
	/// Reads components and attachments of one CR2W scope. In the template file the components are the chunks whose parent id is the entity chunk id; in a streaming buffer every chunk that is not an attachment
	/// or slot is a component. Attachment chunks are recognised by the class name ending in "Attachment" (CHardAttachment, CMeshSkinningAttachment, CAnimatedAttachment), slots by "Slot".
	/// </summary>
	void ReadScope( Cr2wFile file, bool streamed, long entityId )
	{
		var chunks = file.Chunks;
		var slots = new Dictionary<int, (string Type, int Bone)>();
		for ( var i = 0; i < chunks.Count; i++ )
			if ( chunks[i].TypeName.EndsWith( "Slot", StringComparison.Ordinal ) && !chunks[i].TypeName.Contains( "Component" ) )
			{
				var s = TryRead( file, chunks[i] );
				slots[i] = (chunks[i].TypeName, (int)(s?.Get<Cr2wScalar>( "boneIndex" )?.Integer ?? -1));
			}

		for ( var i = 0; i < chunks.Count; i++ )
		{
			var c = chunks[i];
			if ( !streamed && (i == 0 || i == entityId - 1) )
				continue;

			var isAttachment = c.TypeName.EndsWith( "Attachment", StringComparison.Ordinal );
			var isSlot = slots.ContainsKey( i );
			if ( !isAttachment && !isSlot && !streamed && c.ParentId != entityId )
				continue;

			if ( isSlot )
				continue;

			var s = TryRead( file, c );
			if ( isAttachment )
			{
				if ( s is null )
					continue;

				var slotChunk = PtrIndex( s, "parentSlot" );
				Attachments.Add( new EntityAttachment
				{
					TypeName = c.TypeName, ChunkIndex = i, Streamed = streamed,
					ParentChunk = PtrIndex( s, "parent" ), ChildChunk = PtrIndex( s, "child" ),
					ParentSlotName = Text( s, "parentSlotName" ),
					SlotType = slots.TryGetValue( slotChunk, out var sl ) ? sl.Type : "", BoneIndex = slots.TryGetValue( slotChunk, out var sl2 ) ? sl2.Bone : -1,
					Relative = s.Get( "relativeTransform" ) is Cr2wStruct ? RedTransform.Read( new Cr2wStruct( [new Cr2wField( "transform", "EngineTransform", s.Get( "relativeTransform" )! )] ) ) : null,
				} );
				continue;
			}

			if ( s is null )
			{
				Components.Add( new EntityComponent { ChunkIndex = i, Streamed = streamed, TypeName = c.TypeName, Unreadable = true } );
				continue;
			}

			var comp = new EntityComponent
			{
				ChunkIndex = i, Streamed = streamed, TypeName = c.TypeName,
				Name = Text( s, "name" ), Guid = s.Get<Cr2wScalar>( "guid" )?.Text ?? "",
				Local = RedTransform.Read( s ), HasTransform = s.Get<Cr2wStruct>( "transform" ) is not null,
				TransformParentChunk = PtrIndex( s, "transformParent" ),
				Mesh = ResourceOf( file, s.Get( "mesh" ) ),
				Properties = s,
			};

			foreach ( var f in s.Fields )
				if ( SoftTypes.Any( p => f.TypeName.StartsWith( p, StringComparison.Ordinal ) ) && ResourceOf( file, f.Value ) is { } path )
					comp.Resources.Add( new ComponentResource( f.Name, path ) );
			foreach ( var f in s.Get<Cr2wArray>( "drawableFlags" )?.Items.OfType<Cr2wScalar>() ?? [] )
				comp.DrawableFlags.Add( f.Text ?? "" );

			Components.Add( comp );
			if ( c.TypeName == "CAppearanceComponent" && !streamed )
				ReadAppearanceAttachments( file, c );
		}
	}

	/// <summary>
	/// CAppearanceComponent.appearanceAttachments: array (u32 count) of SAppearanceAttachments structs { appearance : CName, attachments : array of SAppearanceAttachment }. The reader keeps the inner array raw
	/// because each element is a struct (parentClass, parentName, childClass, childName, terminated by a u16 0) followed by custom data: u32 size (counting itself), u8 1, u16 class name of the attachment object,
	/// then that object as a struct (leading byte, properties, u16 0). Layout verified on all 4,814 occurrences by <c>entity-sweep</c> (every array ends exactly at its property end).
	/// </summary>
	void ReadAppearanceAttachments( Cr2wFile file, Cr2wChunk chunk )
	{
		var data = file.Data;
		var props = file.ReadProperties( chunk, out _ );
		var prop = props.FirstOrDefault( p => p.Name == "appearanceAttachments" );
		if ( prop is null )
			return;

		var at = prop.Offset;
		var end = prop.Offset + prop.Size;
		var count = (int)BinaryPrimitives.ReadUInt32LittleEndian( data.AsSpan( at ) );
		at += 4;
		for ( var i = 0; i < count; i++ )
		{
			at++; // leading byte
			var appearance = "";
			var list = new List<AppearanceAttachment>();
			while ( true )
			{
				var nameId = BinaryPrimitives.ReadUInt16LittleEndian( data.AsSpan( at ) );
				if ( nameId == 0 )
				{
					at += 2;
					break;
				}

				var typeName = file.Names[BinaryPrimitives.ReadUInt16LittleEndian( data.AsSpan( at + 2 ) )];
				var size = (int)BinaryPrimitives.ReadUInt32LittleEndian( data.AsSpan( at + 4 ) );
				var valueStart = at + 8;
				var valueEnd = at + 4 + size;
				var name = file.Names[nameId];
				if ( name == "appearance" )
					appearance = (Cr2wReader.ReadValueAt( file, typeName, valueStart, valueEnd ) as Cr2wScalar)?.Text ?? "";
				else if ( name == "attachments" )
				{
					var p = valueStart;
					var n = (int)BinaryPrimitives.ReadUInt32LittleEndian( data.AsSpan( p ) );
					p += 4;
					for ( var k = 0; k < n; k++ )
						list.Add( ReadAppearanceAttachment( file, ref p, valueEnd ) );
					if ( p != valueEnd )
						throw new InvalidDataException( $"appearance attachments end {valueEnd - p} bytes off" );
				}

				at = valueEnd;
			}

			AppearanceAttachments.Add( (appearance, list) );
		}

		if ( at != end )
			throw new InvalidDataException( $"appearanceAttachments end {end - at} bytes off" );
	}

	static AppearanceAttachment ReadAppearanceAttachment( Cr2wFile file, ref int p, int limit )
	{
		var data = file.Data;
		var fields = new Dictionary<string, string>();
		p++; // leading byte
		while ( true )
		{
			var nameId = BinaryPrimitives.ReadUInt16LittleEndian( data.AsSpan( p ) );
			if ( nameId == 0 )
			{
				p += 2;
				break;
			}

			var typeName = file.Names[BinaryPrimitives.ReadUInt16LittleEndian( data.AsSpan( p + 2 ) )];
			var size = (int)BinaryPrimitives.ReadUInt32LittleEndian( data.AsSpan( p + 4 ) );
			fields[file.Names[nameId]] = (Cr2wReader.ReadValueAt( file, typeName, p + 8, p + 4 + size ) as Cr2wScalar)?.Text ?? "";
			p += 4 + size;
		}

		var blockSize = (int)BinaryPrimitives.ReadUInt32LittleEndian( data.AsSpan( p ) );
		var blockEnd = p + blockSize;
		if ( blockEnd > limit )
			throw new InvalidDataException( "appearance attachment object runs past the array" );

		var q = p + 4;
		var attachmentClass = "";
		Cr2wStruct? attachment = null;
		if ( data[q++] == 1 )
		{
			attachmentClass = file.Names[BinaryPrimitives.ReadUInt16LittleEndian( data.AsSpan( q ) )];
			q += 2;
			var structEnd = StructEnd( file, q );
			attachment = Cr2wReader.ReadValueAt( file, "SAppearanceAttachmentObject", q, structEnd ) as Cr2wStruct;
			q = structEnd;
		}

		if ( q != blockEnd )
			throw new InvalidDataException( $"appearance attachment object ends {blockEnd - q} bytes off" );

		p = blockEnd;
		return new AppearanceAttachment( fields.GetValueOrDefault( "parentClass", "" ), fields.GetValueOrDefault( "parentName", "" ), fields.GetValueOrDefault( "childClass", "" ), fields.GetValueOrDefault( "childName", "" ), attachmentClass, attachment );
	}

	/// <summary>Offset just after the u16 0 that ends the struct starting (leading byte) at <paramref name="at"/>.</summary>
	static int StructEnd( Cr2wFile file, int at )
	{
		var data = file.Data;
		at++;
		while ( true )
		{
			var nameId = BinaryPrimitives.ReadUInt16LittleEndian( data.AsSpan( at ) );
			if ( nameId == 0 )
				return at + 2;
			at += 4 + (int)BinaryPrimitives.ReadUInt32LittleEndian( data.AsSpan( at + 4 ) );
		}
	}

	/// <summary>Parses an embedded CR2W; null when the bytes are not CR2W or are of an older layout the container reader does not take (a few streamedAttachments data blobs have version 152).</summary>
	static Cr2wFile? TryParse( byte[] bytes )
	{
		if ( !Cr2wFile.IsCr2w( bytes ) )
			return null;

		try { return Cr2wFile.Parse( bytes ); }
		catch ( Exception ex ) when ( ex is InvalidDataException or ArgumentOutOfRangeException or IndexOutOfRangeException ) { return null; }
	}

	static Cr2wStruct? TryRead( Cr2wFile file, Cr2wChunk chunk )
	{
		try { return Cr2wReader.ReadChunk( file, chunk, out _ ); }
		catch ( InvalidDataException ) { return null; }
	}

	/// <summary>Chunk index a ptr property points at (the stored value is the chunk index plus one), -1 when empty or absent.</summary>
	static int PtrIndex( Cr2wStruct s, string name ) => s.Get( name ) is Cr2wScalar { Integer: > 0 } p ? (int)p.Integer - 1 : -1;

	static string Text( Cr2wStruct s, string name ) => s.Get<Cr2wScalar>( name )?.Text ?? "";

	static bool Flag( Cr2wStruct s, string name ) => s.Get<Cr2wScalar>( name ) is { Integer: not 0 };

	static IEnumerable<Cr2wStruct> Structs( Cr2wStruct s, string name ) => s.Get<Cr2wArray>( name )?.Items.OfType<Cr2wStruct>() ?? [];

	static List<string> Names( Cr2wStruct s, string name ) => [.. s.Get<Cr2wArray>( name )?.Items.OfType<Cr2wScalar>().Select( x => x.Text ?? "" ) ?? []];

	static RedTransform RedTransformOf( Cr2wStruct owner ) => RedTransform.Read( owner );

	static ColorShift? Shift( Cr2wStruct? s ) => s is null ? null : new ColorShift( (int)(s.Get<Cr2wScalar>( "hue" )?.Integer ?? 0), (int)(s.Get<Cr2wScalar>( "saturation" )?.Integer ?? 0), (int)(s.Get<Cr2wScalar>( "luminance" )?.Integer ?? 0) );

	/// <summary>Depot path of a handle (negative = import n) or soft handle (the stored path); null for empty or in-file handles.</summary>
	static string? HandlePath( Cr2wFile file, Cr2wValue? v )
	{
		if ( v is not Cr2wScalar s )
			return null;
		if ( s.Text is { Length: > 0 } text )
			return text;
		return s.Integer < 0 && -s.Integer <= file.Imports.Count ? file.Imports[(int)(-s.Integer - 1)].Path : null;
	}

	static string? ResourceOf( Cr2wFile file, Cr2wValue? v ) => HandlePath( file, v );
}

/// <summary>
/// A component of an entity after include, override and appearance resolution. <see cref="Matrix"/> maps the component's local space to the entity's space (12 floats, row-vector convention, 3x3 rows with scale folded in, then the translation; RED metres, Z up).
/// <see cref="BoneAttached"/> is set when the attachment chain goes through a skeleton (skinning, animated attachment or bone slot): the matrix then only holds the component's own transform and the true pose depends on the rig and the animation.
/// </summary>
public sealed class ResolvedPart
{
	public required EntityComponent Component { get; init; }
	/// <summary>Template that defines the component (an included base template, an appearance template or the template itself).</summary>
	public required string TemplatePath { get; init; }
	public string? Mesh { get; init; }
	public required float[] Matrix { get; init; }
	public bool BoneAttached { get; init; }
	/// <summary>The chain named an EntitySlot or attachment parent this resolver could not find (matrix ignores it).</summary>
	public bool BrokenChain { get; init; }
	public string? Appearance { get; init; }
}

/// <summary>
/// Loads and caches entity templates and resolves them. Resolution order: the templates named in <c>includes</c> first (recursively, base first), then the template's own components; a component of the
/// same name and class as an inherited one replaces the inherited one's <c>mesh</c> and <c>transform</c> only when the template's <c>overrides</c> lists that property for the component (otherwise the inherited values stay),
/// and a component with a new name is added. An appearance adds the components of its included templates (resolved recursively).
/// </summary>
public sealed class EntityLibrary
{
	const int MaxDepth = 12;
	readonly Func<string, byte[]?> _read;
	readonly Dictionary<string, EntityTemplate?> _cache = new( StringComparer.OrdinalIgnoreCase );

	public EntityLibrary( Func<string, byte[]?> read ) => _read = read;

	public int Loaded => _cache.Count( c => c.Value is not null );
	public int Missing => _cache.Count( c => c.Value is null );

	public EntityTemplate? Get( string path )
	{
		var key = path.Replace( "\\", "/" ).Trim( '/' );
		if ( _cache.TryGetValue( key, out var t ) )
			return t;

		var bytes = _read( key );
		t = bytes is null ? null : EntityTemplate.Parse( bytes );
		if ( t is not null )
			t.Path = key;
		_cache[key] = t;
		return t;
	}

	/// <summary>The appearance names a template offers (its own plus its included templates', first occurrence wins).</summary>
	public List<EntityAppearance> AllAppearances( string path )
	{
		var list = new List<EntityAppearance>();
		var seen = new HashSet<string>();
		void Walk( string p, int depth )
		{
			if ( depth > MaxDepth || Get( p ) is not { } t )
				return;
			foreach ( var a in t.Appearances.Where( a => !a.WasIncluded ) )
				if ( seen.Add( a.Name ) )
					list.Add( a );
			foreach ( var inc in t.Includes )
				Walk( inc, depth + 1 );
			foreach ( var a in t.Appearances.Where( a => a.WasIncluded ) )
				if ( seen.Add( a.Name ) )
					list.Add( a );
		}

		Walk( path, 0 );
		return list;
	}

	/// <summary>Resolved components of a template. <paramref name="appearance"/> null or "" takes no appearance; "*" takes the first one the template offers.</summary>
	public List<ResolvedPart> Resolve( string path, string? appearance = null )
	{
		var parts = new List<ResolvedPart>();
		ResolveInto( path, parts, 0 );
		if ( !string.IsNullOrEmpty( appearance ) )
		{
			var all = AllAppearances( path );
			var chosen = appearance == "*" ? all.FirstOrDefault() : all.FirstOrDefault( a => a.Name == appearance );
			if ( chosen is not null )
			{
				// The base entity's CAppearanceComponent says which appearance components are skinned or animated onto its skeleton.
				var skeletal = new HashSet<string>();
				CollectSkeletalChildren( path, chosen.Name, skeletal, 0 );
				foreach ( var tp in chosen.IncludedTemplates )
				{
					var sub = new List<ResolvedPart>();
					ResolveInto( tp, sub, 1 );
					foreach ( var p in sub )
						parts.Add( new ResolvedPart { Component = p.Component, TemplatePath = p.TemplatePath, Mesh = p.Mesh, Matrix = p.Matrix, BoneAttached = p.BoneAttached || skeletal.Contains( p.Component.Name ), BrokenChain = p.BrokenChain, Appearance = chosen.Name } );
				}
			}
		}

		return parts;
	}

	void CollectSkeletalChildren( string path, string appearance, HashSet<string> into, int depth )
	{
		if ( depth > MaxDepth || Get( path ) is not { } t )
			return;

		foreach ( var (name, list) in t.AppearanceAttachments )
			if ( name == appearance )
				foreach ( var a in list.Where( a => a.AttachmentClass is "CMeshSkinningAttachment" or "CAnimatedAttachment" ) )
					into.Add( a.ChildName );
		foreach ( var inc in t.Includes )
			CollectSkeletalChildren( inc, appearance, into, depth + 1 );
	}

	void ResolveInto( string path, List<ResolvedPart> into, int depth )
	{
		if ( depth > MaxDepth || Get( path ) is not { } t )
			return;

		var inherited = new List<ResolvedPart>();
		foreach ( var inc in t.Includes )
			ResolveInto( inc, inherited, depth + 1 );

		var own = ResolveOwn( t );
		foreach ( var p in own )
		{
			var i = inherited.FindIndex( b => b.Component.Name == p.Component.Name && b.Component.TypeName == p.Component.TypeName && p.Component.Name.Length > 0 );
			if ( i < 0 )
			{
				inherited.Add( p );
				continue;
			}

			var o = t.Overrides.FirstOrDefault( x => x.ComponentName == p.Component.Name );
			var b = inherited[i];
			var takeMesh = o is not null && o.Properties.Contains( "mesh" );
			var takeTransform = o is not null && o.Properties.Contains( "transform" );
			inherited[i] = new ResolvedPart
			{
				Component = takeMesh || takeTransform ? p.Component : b.Component, TemplatePath = takeMesh || takeTransform ? p.TemplatePath : b.TemplatePath,
				Mesh = takeMesh ? p.Mesh : b.Mesh, Matrix = takeTransform ? p.Matrix : b.Matrix, BoneAttached = b.BoneAttached, BrokenChain = b.BrokenChain,
			};
		}

		into.AddRange( inherited );
	}

	static List<ResolvedPart> ResolveOwn( EntityTemplate t )
	{
		var result = new List<ResolvedPart>();
		var byScope = t.Components.ToDictionary( c => (c.Streamed, c.ChunkIndex) );
		var attachments = t.Attachments.ToDictionary( a => (a.Streamed, a.ChunkIndex) );
		foreach ( var c in t.Components )
		{
			var (matrix, bone, broken) = ChainMatrix( t, c, byScope, attachments, 0 );
			result.Add( new ResolvedPart { Component = c, TemplatePath = t.Path, Mesh = c.Mesh, Matrix = matrix, BoneAttached = bone, BrokenChain = broken } );
		}

		return result;
	}

	static (float[] Matrix, bool Bone, bool Broken) ChainMatrix( EntityTemplate t, EntityComponent c, Dictionary<(bool, int), EntityComponent> comps, Dictionary<(bool, int), EntityAttachment> atts, int depth )
	{
		var local = c.Local.ToMatrix();
		if ( c.TransformParentChunk < 0 )
			return (local, false, false);
		if ( depth > MaxDepth || !atts.TryGetValue( (c.Streamed, c.TransformParentChunk), out var a ) )
			return (local, false, true);

		var bone = a.TypeName is "CMeshSkinningAttachment" or "CAnimatedAttachment" || a.SlotType == "CSkeletonBoneSlot";
		var broken = false;
		if ( a.Relative is { } rel )
			local = RedTransform.Combine( local, rel.ToMatrix() );

		if ( a.ParentSlotName.Length > 0 && !bone )
		{
			var slot = t.Slots.FirstOrDefault( s => s.Name == a.ParentSlotName );
			if ( slot is not null && slot.BoneName.Length == 0 )
				local = RedTransform.Combine( local, slot.Transform.ToMatrix() );
			else if ( slot is not null )
				bone = true;
			else
				broken = true;
		}

		if ( a.ParentChunk >= 0 && comps.TryGetValue( (c.Streamed, a.ParentChunk), out var parent ) )
		{
			var (pm, pbone, pbroken) = ChainMatrix( t, parent, comps, atts, depth + 1 );
			return (RedTransform.Combine( local, pm ), bone || pbone, broken || pbroken);
		}

		return (local, bone, broken);
	}
}
