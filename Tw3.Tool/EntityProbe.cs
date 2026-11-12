using System.Diagnostics;
using Tw3.Archive;
using Tw3.CR2W;
using Tw3.Formats;

/// <summary>Offline probes for entity templates (.w2ent) and the placement table of a world.</summary>
static partial class EntityProbe
{
	const string Bundles = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles";
	static void Bump( Dictionary<string, int> d, string key, int n = 1 ) => d[key] = d.GetValueOrDefault( key ) + n;

	public static int Run( string[] args )
	{
		switch ( args[0] )
		{
			case "entity-sweep": return Sweep( args.Length > 1 ? args[1] : "" );
			case "entity-inspect": return Inspect( args[1], args.Length > 2 ? args[2] : null );
			case "entity-placements": return Placements( args[1], args.Length > 2 ? args[2] : "", args.Length > 3 ? args[3] : null );
			default: Console.Error.WriteLine( $"unknown entity command {args[0]}" ); return 2;
		}
	}

	static void CollectRaw( Cr2wValue v, string where, Dictionary<string, int> raw )
	{
		switch ( v )
		{
			case Cr2wStruct s:
				foreach ( var f in s.Fields )
				{
					if ( f.Value is Cr2wRaw r ) Bump( raw, $"{where}.{f.Name} : {r.TypeName}" );
					else CollectRaw( f.Value, $"{where}.{f.Name}", raw );
				}
				break;
			case Cr2wArray a:
				foreach ( var item in a.Items.Take( 1 ) ) CollectRaw( item, where + "[]", raw );
				break;
		}
	}

	// Tw3.Tool entity-sweep [path prefix] - EntityTemplate.Parse over every .w2ent: failures, component/attachment/slot types, pointer consistency, appearance attachments, undecoded property types
	static int Sweep( string prefix )
	{
		using var index = BundleIndex.Open( Bundles );
		var files = index.Files.Where( f => f.Key.EndsWith( ".w2ent", StringComparison.OrdinalIgnoreCase ) && f.Key.StartsWith( prefix, StringComparison.OrdinalIgnoreCase ) ).ToList();
		var watch = Stopwatch.StartNew();
		int ok = 0, bad = 0, comps = 0, streamedComps = 0, unreadable = 0, atts = 0;
		int attOk = 0, attChildMismatch = 0, attBadPtr = 0, tpNotAttachment = 0, tpMismatch = 0, tpTotal = 0;
		int aaTotal = 0, aaFiles = 0, aaWithObject = 0, withAppearances = 0, withIncludes = 0, relative = 0;
		var failures = new Dictionary<string, int>();
		var compTypes = new Dictionary<string, int>();
		var attTypes = new Dictionary<string, int>();
		var slotTypes = new Dictionary<string, int>();
		var aaClasses = new Dictionary<string, int>();
		var aaPairs = new Dictionary<string, int>();
		var raw = new Dictionary<string, int>();
		var paramTypes = new Dictionary<string, int>();
		var streamedAttClasses = new Dictionary<string, int>();
		var missingImports = new Dictionary<string, int>();
		var mismatchKinds = new Dictionary<string, int>();
		var mismatchExamples = new List<string>();
		int streamUnreadable = 0, streamedAttOld = 0;
		foreach ( var (path, entry) in files )
		{
			EntityTemplate t;
			try { t = EntityTemplate.Parse( entry.Bundle.Read( entry ) ); }
			catch ( Exception ex )
			{
				bad++;
				Bump( failures, ex.GetType().Name + ": " + (ex.Message.Length > 80 ? ex.Message[..80] : ex.Message) );
				if ( bad <= 5 ) Console.WriteLine( $"  FAIL {path}: {ex}" );
				continue;
			}

			ok++;
			if ( t.StreamUnreadable ) streamUnreadable++;
			streamedAttOld += t.StreamedAttachments.Count( s => s.AttachmentClass.Length == 0 );
			if ( t.Appearances.Count > 0 ) withAppearances++;
			if ( t.Includes.Count > 0 ) withIncludes++;
			foreach ( var inc in t.Includes.Concat( t.Appearances.SelectMany( a => a.IncludedTemplates ) ) )
				if ( !index.TryGet( inc, out _ ) ) Bump( missingImports, "template " + inc );
			foreach ( var p in t.ParamTypes ) Bump( paramTypes, p );
			foreach ( var sa in t.StreamedAttachments ) Bump( streamedAttClasses, $"{sa.ParentClass} -> {sa.ChildClass} via {sa.AttachmentClass}" );

			var byChunk = t.Components.ToDictionary( c => (c.Streamed, c.ChunkIndex) );
			var attByChunk = t.Attachments.ToDictionary( a => (a.Streamed, a.ChunkIndex) );
			foreach ( var c in t.Components )
			{
				comps++;
				if ( c.Streamed ) streamedComps++;
				if ( c.Unreadable ) unreadable++;
				Bump( compTypes, c.TypeName + (c.Streamed ? " (streamed)" : "") );
				CollectRaw( c.Properties, c.TypeName, raw );
				if ( c.TransformParentChunk >= 0 )
				{
					tpTotal++;
					if ( !attByChunk.TryGetValue( (c.Streamed, c.TransformParentChunk), out var a ) ) tpNotAttachment++;
					else if ( a.ChildChunk != c.ChunkIndex ) tpMismatch++;
				}
			}

			CollectRaw( t.EntityProperties, "entity", raw );
			foreach ( var a in t.Attachments )
			{
				atts++;
				Bump( attTypes, a.TypeName + (a.Streamed ? " (streamed)" : "") + (a.SlotType.Length > 0 ? " slot " + a.SlotType : "") );
				if ( a.Relative is not null ) relative++;
				if ( a.ParentChunk < 0 || a.ChildChunk < 0 ) { attBadPtr++; continue; }
				if ( !byChunk.TryGetValue( (a.Streamed, a.ChildChunk), out var child ) ) { attChildMismatch++; Bump( mismatchKinds, $"child chunk is not a component: {a.TypeName}/{(t.Attachments.Count > 0 ? "" : "")}" ); if ( mismatchExamples.Count < 6 ) mismatchExamples.Add( $"{path} {a.TypeName} chunk {a.ChunkIndex} parent {a.ParentChunk} child {a.ChildChunk} streamed {a.Streamed}" ); continue; }
				if ( child.TransformParentChunk != a.ChunkIndex ) { attChildMismatch++; Bump( mismatchKinds, $"child {child.TypeName} has transformParent {(child.TransformParentChunk < 0 ? "none" : "another attachment")}: {a.TypeName}" ); if ( mismatchExamples.Count < 6 ) mismatchExamples.Add( $"{path} {a.TypeName} chunk {a.ChunkIndex} child {a.ChildChunk} ({child.TypeName}) has transformParent {child.TransformParentChunk}" ); } else attOk++;
			}

			if ( t.AppearanceAttachments.Count > 0 ) aaFiles++;
			foreach ( var (appearance, list) in t.AppearanceAttachments )
				foreach ( var a in list )
				{
					aaTotal++;
					if ( a.Attachment is not null ) aaWithObject++;
					Bump( aaClasses, a.AttachmentClass );
					Bump( aaPairs, $"{a.ParentClass} <- {a.ChildClass}" );
					if ( a.Attachment is not null ) CollectRaw( a.Attachment, "SAppearanceAttachment." + a.AttachmentClass, raw );
				}
		}

		Console.WriteLine( $".w2ent {files.Count}: parsed {ok}, failed {bad} in {watch.Elapsed.TotalSeconds:F0}s" );
		foreach ( var (k, n) in failures.OrderByDescending( x => x.Value ).Take( 10 ) ) Console.WriteLine( $"  fail {n,6}  {k}" );
		Console.WriteLine( $"templates with includes {withIncludes}, with appearances {withAppearances}; include/appearance template paths missing from the bundles: {missingImports.Count} distinct" );
		foreach ( var (k, n) in missingImports.OrderByDescending( x => x.Value ).Take( 5 ) ) Console.WriteLine( $"  missing {n}x {k}" );
		Console.WriteLine( $"components {comps} (streamed {streamedComps}, unreadable {unreadable}); attachments {atts} (relativeTransform {relative}); attachment with an empty pointer {attBadPtr}; attachment child missing or its transformParent is another chunk {attChildMismatch}, consistent {attOk}" );
		Console.WriteLine( $"components with transformParent {tpTotal}: not an attachment chunk {tpNotAttachment}, attachment's child is another chunk {tpMismatch}" );
		Console.WriteLine( $"appearance attachments {aaTotal} in {aaFiles} files, with attachment object {aaWithObject}" );
		void Dump( string title, Dictionary<string, int> d, int max = 40 ) { Console.WriteLine( title ); foreach ( var (k, n) in d.OrderByDescending( x => x.Value ).Take( max ) ) Console.WriteLine( $"  {n,8}  {k}" ); }
		Console.WriteLine( $"entities whose streamingDataBuffer is unreadable: {streamUnreadable}; streamedAttachments whose data is not readable (older CR2W): {streamedAttOld}" );
		Dump( "attachment/child mismatch kinds", mismatchKinds ); foreach ( var m in mismatchExamples ) Console.WriteLine( "  e.g. " + m );
		Dump( "component types", compTypes, 70 ); Dump( "attachment types", attTypes ); Dump( "appearance attachment classes", aaClasses ); Dump( "appearance attachment parent <- child classes", aaPairs, 15 );
		Dump( "streamed attachment classes", streamedAttClasses, 15 ); Dump( "template param types", paramTypes, 15 ); Dump( "undecoded (raw) property values", raw );
		return 0;
	}

	static string F( float[] m ) => $"pos ({m[9]:F2}, {m[10]:F2}, {m[11]:F2}) yaw {MathF.Atan2( m[1], m[0] ) * 180 / MathF.PI:F1} scale {MathF.Sqrt( m[0] * m[0] + m[1] * m[1] + m[2] * m[2] ):F2}";

	// Tw3.Tool entity-inspect <w2ent path> [appearance|*] - one template: includes, appearances, slots, component tree with attachments, then the resolved parts (mesh, matrix to entity space)
	static int Inspect( string path, string? appearance )
	{
		using var index = BundleIndex.Open( Bundles );
		var lib = new EntityLibrary( p => index.TryGet( p, out var e ) ? e.Bundle.Read( e ) : null );
		var t = lib.Get( path );
		if ( t is null ) { Console.WriteLine( "not found" ); return 1; }
		Console.WriteLine( $"{t.Path}: entity {t.EntityType} (class {t.EntityClass}), version {t.Version}, streaming distance {t.StreamingDistance}, tags [{string.Join( ", ", t.Tags )}]" );
		foreach ( var i in t.Includes ) Console.WriteLine( $"  include {i}" );
		foreach ( var o in t.Overrides ) Console.WriteLine( $"  override {o.ComponentName} ({o.ClassName}): {string.Join( ", ", o.Properties )}" );
		foreach ( var a in t.Appearances ) Console.WriteLine( $"  appearance {a.Name}{(a.WasIncluded ? " (inherited)" : "")}: {a.IncludedTemplates.Count} templates, collapsed [{string.Join( ", ", a.CollapsedComponents )}]" );
		foreach ( var s in t.Slots.Take( 12 ) ) Console.WriteLine( $"  slot {s.Name} on {s.ComponentName} bone '{s.BoneName}' {F( s.Transform.ToMatrix() )}" );
		Console.WriteLine( $"  template params: {string.Join( ", ", t.ParamTypes.Distinct() )}" );
		foreach ( var c in t.Components )
			Console.WriteLine( $"  [{(c.Streamed ? "s" : "m")}{c.ChunkIndex}] {c.TypeName} '{c.Name}' {(c.HasTransform ? F( c.Local.ToMatrix() ) : "no transform")} parentAtt {c.TransformParentChunk} mesh {c.Mesh ?? "-"}{string.Concat( c.Resources.Where( r => r.Property != "mesh" ).Select( r => $" {r.Property}={r.Path}" ) )}" );
		foreach ( var a in t.Attachments )
			Console.WriteLine( $"  attachment [{(a.Streamed ? "s" : "m")}{a.ChunkIndex}] {a.TypeName} parent {a.ParentChunk} -> child {a.ChildChunk} slot '{a.ParentSlotName}' {a.SlotType} bone {a.BoneIndex}" );
		foreach ( var (ap, list) in t.AppearanceAttachments.Take( 3 ) )
			Console.WriteLine( $"  appearance attachments '{ap}': {list.Count}, e.g. {string.Join( "; ", list.Take( 4 ).Select( x => $"{x.ParentName} <- {x.ChildName} via {x.AttachmentClass}" ) )}" );
		foreach ( var sa in t.StreamedAttachments.Take( 4 ) ) Console.WriteLine( $"  streamed attachment {sa.ParentName} <- {sa.ChildName} via {sa.AttachmentClass} (embedded v{sa.EmbeddedVersion})" );
		var parts = lib.Resolve( path, appearance );
		Console.WriteLine( $"resolved parts ({parts.Count}, appearance {appearance ?? "none"}):" );
		foreach ( var p in parts.Where( p => p.Mesh is not null ).Take( 60 ) )
			Console.WriteLine( $"  {p.Component.TypeName} '{p.Component.Name}' mesh {p.Mesh} {F( p.Matrix )}{(p.BoneAttached ? " [bone-attached]" : "")}{(p.BrokenChain ? " [broken chain]" : "")} from {p.TemplatePath}{(p.Appearance is null ? "" : " (appearance " + p.Appearance + ")")}" );
		return 0;
	}

	// Tw3.Tool entity-placements <w2w path> [layer path prefix] [tsv out] - the world-space placement table (sector objects + entity templates + layer components) of the layers under the prefix, with counts and the terrain cross-check
	static int Placements( string worldPath, string layerPrefix, string? tsv )
	{
		using var index = BundleIndex.Open( Bundles );
		var hashes = WorldProbe.PathHashes( index );
		var lib = new EntityLibrary( p => index.TryGet( p, out var e ) ? e.Bundle.Read( e ) : null );
		var world = W2World.Parse( index.Read( worldPath ) );
		var all = new List<PlacementRow>();
		var stats = new PlacementStats();
		int layers = 0, layerFail = 0;
		foreach ( var (_, li) in world.AllLayers() )
		{
			var lp = BundleIndex.NormalizePath( li.DepotPath );
			if ( !lp.StartsWith( layerPrefix, StringComparison.OrdinalIgnoreCase ) || !index.TryGet( lp, out var entry ) ) continue;
			W2Layer layer;
			try { layer = W2Layer.Parse( entry.Bundle.Read( entry ) ); }
			catch ( Exception ex ) { layerFail++; Console.WriteLine( $"  layer FAIL {lp}: {ex.Message}" ); continue; }
			layers++;
			var s = new PlacementStats();
			all.AddRange( PlacementTable.Build( lp, layer, lib, h => hashes.GetValueOrDefault( h ), s ) );
			stats.Add( s );
		}

		Console.WriteLine( $"{worldPath}, layers under '{layerPrefix}': {layers} (failed {layerFail}); templates loaded {lib.Loaded}, missing {lib.Missing}" );
		Console.WriteLine( $"placement rows {all.Count}" );
		foreach ( var g in all.GroupBy( r => (r.Source, r.SectorType) ).OrderBy( g => g.Key ) ) Console.WriteLine( $"  {g.Key.Source,-18} type {g.Key.SectorType,2}: {g.Count(),8}" );

		// Resolution of mesh-like rows.
		bool IsMeshRow( PlacementRow r ) => r.Source != PlacementSource.SectorObject || r.SectorType is 1 or 2 or 7;
		var meshRows = all.Where( IsMeshRow ).ToList();
		var distinct = meshRows.Where( r => r.Resource is not null ).Select( r => r.Resource! ).Distinct( StringComparer.OrdinalIgnoreCase ).ToList();
		var meshInBundles = distinct.Count( p => index.TryGet( p, out _ ) );
		int parsed = 0, parseFail = 0, drawChunks = 0, materials = 0, skinned = 0;
		foreach ( var p in distinct.Where( p => p.EndsWith( ".w2mesh", StringComparison.OrdinalIgnoreCase ) && index.TryGet( p, out _ ) ) )
		{
			try { var m = W2Mesh.Parse( index.Read( p ) ); parsed++; drawChunks += m.Chunks.Count( c => !c.IsShadowOnly ); materials += m.Materials.Count; if ( m.IsSkinned ) skinned++; }
			catch ( Exception ) { parseFail++; }
		}

		Console.WriteLine( $"mesh-like rows {meshRows.Count} (sector 1/2/7 + entity mesh components): resource resolved {meshRows.Count( r => r.Resource is not null )}, hash not in bundles {meshRows.Count( r => r.Resource is null )}; distinct resources {distinct.Count}, present in bundles {meshInBundles}" );
		Console.WriteLine( $"  .w2mesh parsed {parsed} (failed {parseFail}), {drawChunks} drawable chunks, {materials} material refs, skinned meshes {skinned}" );
		Console.WriteLine( $"entities {stats.Entities}; with template {stats.EntitiesWithTemplate} (missing template {stats.MissingTemplates}, resolved to >= 1 mesh {stats.TemplateResolvedToMesh}, no mesh component {stats.TemplateWithoutMesh}); sector resources not in bundles {stats.UnresolvedSectorResources}" );
		foreach ( var (k, n) in stats.MissingTemplatePaths.OrderByDescending( x => x.Value ).Take( 5 ) ) Console.WriteLine( $"  missing template {n}x {k}" );
		Console.WriteLine( $"entity-derived mesh rows: template {all.Count( r => r.Source == PlacementSource.TemplateComponent )} (bone-attached {all.Count( r => r.BoneAttached )}, broken chain {all.Count( r => r.BrokenChain )}), layer {all.Count( r => r.Source == PlacementSource.LayerComponent )}; also present as sector object at the same place: template {all.Count( r => r.DuplicatesSector && r.Source == PlacementSource.TemplateComponent )}, layer {all.Count( r => r.DuplicatesSector && r.Source == PlacementSource.LayerComponent )}" );
		Console.WriteLine( "non-mesh components of entities (skipped):" );
		foreach ( var (k, n) in stats.NonMeshComponents.OrderByDescending( x => x.Value ).Take( 15 ) ) Console.WriteLine( $"  {n,8}  {k}" );
		Console.WriteLine( "sector resource extensions:" );
		foreach ( var g in all.Where( r => r.Source == PlacementSource.SectorObject ).GroupBy( r => (r.SectorType, Ext: r.Resource is null ? "(unresolved)" : Path.GetExtension( r.Resource ).ToLowerInvariant()) ).OrderBy( g => g.Key ) ) Console.WriteLine( $"  type {g.Key.SectorType,2} {g.Key.Ext,-14} {g.Count(),8}" );

		// Terrain cross-check (stitched level-0 height maps, image column = +X, row = +Y, see FORMATS).
		return TerrainCheck( index, world, all, tsv );
	}
}
