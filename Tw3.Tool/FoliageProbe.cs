using Tw3.Archive;
using Tw3.CR2W;
using Tw3.Formats;

/// <summary>Offline sweeps for vegetation: foliage cells (.flyr), brushes (.vbrush) and SpeedTree resources (.srt).</summary>
static class FoliageProbe
{
	const string Bundles = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles";

	static void Bump( Dictionary<string, int> d, string key, int n = 1 ) => d[key] = d.GetValueOrDefault( key ) + n;

	/// <summary>Dispatches the foliage-* and srt-* commands.</summary>
	public static int Run( string[] args )
	{
		switch ( args[0] )
		{
			case "foliage-sweep": return Sweep();
			case "srt-sweep": return SrtProbe.Sweep();
			case "srt-sweep-header": return SrtSweep();
			case "srt-mesh": return SrtProbe.Mesh( args );
			case "srt-build-sweep": return TreeProbe.BuildSweep( args );
			case "foliage-world": return TreeProbe.World( args );
			case "foliage-export": return TreeProbe.Export( args );
			default: Console.Error.WriteLine( $"unknown foliage command {args[0]}" ); return 2;
		}
	}

	// Tw3.Tool foliage-sweep - parse every .flyr and .vbrush: instance counts per world, .srt resolution,
	// yaw/scale/z ranges, bbox and cell containment, brush entry ranges. Numbers quoted in docs\S4_WORLD.md.
	public static int Sweep()
	{
		using var index = BundleIndex.Open( Bundles );
		int files = 0, bad = 0, instances = 0, treeInst = 0, grassInst = 0, treeTypes = 0, treesPresent = 0;
		int outsideBbox = 0, outsideCell = 0, nameMismatch = 0, treeOutsideBbox = 0, grassOutsideBbox = 0;
		var versions = new Dictionary<string, int>();
		var perWorld = new Dictionary<string, (int cells, long inst)>();
		var failures = new Dictionary<string, int>();
		var treeUse = new Dictionary<string, int>();
		float minScale = 1e9f, maxScale = -1e9f, maxLenErr = 0, minZ = 1e9f, maxZ = -1e9f;

		foreach ( var (path, entry) in index.Files.Where( f => f.Key.EndsWith( ".flyr", StringComparison.OrdinalIgnoreCase ) ) )
		{
			files++;
			W2FoliageCell cell;
			try { cell = W2FoliageCell.Parse( entry.Bundle.Read( entry ) ); }
			catch ( Exception ex ) { bad++; Bump( failures, ex.Message[..Math.Min( 70, ex.Message.Length )] ); if ( bad <= 5 ) Console.WriteLine( $"  FAIL {path}: {ex.Message}" ); continue; }

			Bump( versions, $"version {cell.Version}" );
			var m = System.Text.RegularExpressions.Regex.Match( Path.GetFileName( path ), @"foliage_(-?[\d.]+)_(-?[\d.]+)\.flyr" );
			if ( !m.Success || Math.Abs( double.Parse( m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture ) - cell.CellMin.X ) > 0.01
				|| Math.Abs( double.Parse( m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture ) - cell.CellMin.Y ) > 0.01 )
				nameMismatch++;

			var parts = path.Split( '/' );
			var world = parts.Length > 2 && parts[0] == "levels" ? $"{parts[0]}/{parts[1]}" : parts[0] + "/" + (parts.Length > 1 ? parts[1] : "");
			var pw = perWorld.GetValueOrDefault( world );
			perWorld[world] = (pw.cells + 1, pw.inst + cell.InstanceCount);

			foreach ( var (tree, list, isGrass) in cell.Trees.Select( t => (t.Tree, t.Instances, false) ).Concat( cell.Grass.Select( t => (t.Tree, t.Instances, true) ) ) )
			{
				treeTypes++;
				if ( index.TryGet( tree, out _ ) ) treesPresent++;
				Bump( treeUse, tree, list.Count );
				foreach ( var i in list )
				{
					instances++;
					if ( isGrass ) grassInst++; else treeInst++;
					if ( i.X < cell.BoundsMin.X - 0.01f || i.X > cell.BoundsMax.X + 0.01f || i.Y < cell.BoundsMin.Y - 0.01f || i.Y > cell.BoundsMax.Y + 0.01f || i.Z < cell.BoundsMin.Z - 0.01f || i.Z > cell.BoundsMax.Z + 0.01f ) { outsideBbox++; if ( isGrass ) grassOutsideBbox++; else treeOutsideBbox++; }
					if ( i.X < cell.CellMin.X - 0.01f || i.X > cell.CellMax.X + 0.01f || i.Y < cell.CellMin.Y - 0.01f || i.Y > cell.CellMax.Y + 0.01f ) outsideCell++;
					minScale = Math.Min( minScale, i.Scale ); maxScale = Math.Max( maxScale, i.Scale );
					minZ = Math.Min( minZ, i.Z ); maxZ = Math.Max( maxZ, i.Z );
					maxLenErr = Math.Max( maxLenErr, Math.Abs( i.CosYaw * i.CosYaw + i.SinYaw * i.SinYaw - 1 ) );
				}
			}
		}

		Console.WriteLine( $".flyr {files} files: parsed {files - bad}, failed {bad}; file name disagrees with gridbbox {nameMismatch}" );
		foreach ( var (k, n) in failures.OrderByDescending( x => x.Value ).Take( 5 ) ) Console.WriteLine( $"  fail {n}  {k}" );
		foreach ( var (k, n) in versions ) Console.WriteLine( $"  {k}: {n}" );
		Console.WriteLine( $"instances {instances} (tree {treeInst}, grass {grassInst}); outside the file's bbox {outsideBbox} (tree {treeOutsideBbox}, grass {grassOutsideBbox}); outside the cell rectangle {outsideCell}" );
		Console.WriteLine( $"tree type records {treeTypes} (resource present in bundles {treesPresent}), distinct trees {treeUse.Count}" );
		Console.WriteLine( $"scale {minScale:F3}..{maxScale:F3}; z {minZ:F1}..{maxZ:F1}; max | cos^2 + sin^2 - 1 | {maxLenErr:E2}" );
		foreach ( var (k, v) in perWorld.OrderBy( x => x.Key ) ) Console.WriteLine( $"  {k}: {v.cells} cells, {v.inst} instances" );
		foreach ( var (k, n) in treeUse.OrderByDescending( x => x.Value ).Take( 8 ) ) Console.WriteLine( $"  most used: {n,8}  {k}" );

		int brushes = 0, entries = 0, badBrush = 0, entriesOk = 0;
		float minSize = 1e9f, maxSize = -1e9f, minVar = 1e9f, maxVar = -1e9f, minRad = 1e9f, maxRad = -1e9f;
		var resources = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		foreach ( var (path, entry) in index.Files.Where( f => f.Key.EndsWith( ".vbrush", StringComparison.OrdinalIgnoreCase ) ) )
		{
			brushes++;
			try
			{
				var b = W2VegetationBrush.Parse( entry.Bundle.Read( entry ) );
				if ( b.Entries.Count == 0 ) Bump( failures, "vbrush with no entries" );
				foreach ( var e in b.Entries )
				{
					entries++;
					resources.Add( e.Resource );
					if ( index.TryGet( e.Resource, out _ ) ) entriesOk++;
					minSize = Math.Min( minSize, e.Size ); maxSize = Math.Max( maxSize, e.Size );
					minVar = Math.Min( minVar, e.SizeVariation ); maxVar = Math.Max( maxVar, e.SizeVariation );
					minRad = Math.Min( minRad, e.RadiusScale ); maxRad = Math.Max( maxRad, e.RadiusScale );
				}
			}
			catch ( Exception ex ) { badBrush++; Console.WriteLine( $"  FAIL {path}: {ex.Message}" ); }
		}

		Console.WriteLine( $".vbrush {brushes} files: failed {badBrush}; entries {entries} over {resources.Count} distinct .srt, resource present in bundles {entriesOk}" );
		Console.WriteLine( $"  size {minSize:F2}..{maxSize:F2}; sizeVar {minVar:F2}..{maxVar:F2}; radiusScale {minRad:F2}..{maxRad:F2}" );
		return 0;
	}

	// Tw3.Tool srt-sweep - parse every .srt with SrtTree.Parse: blob header invariants, bounds, imports.
	public static int SrtSweep()
	{
		using var index = BundleIndex.Open( Bundles );
		int files = 0, bad = 0, chunksOtherThanOne = 0, importsTotal = 0;
		var signatures = new Dictionary<string, int>();
		var words = new Dictionary<string, int>();
		var importClasses = new Dictionary<string, int>();
		var failures = new Dictionary<string, int>();
		var propSizes = new Dictionary<string, int>();
		var propNames = new Dictionary<string, int>();
		var oddExamples = new List<string>();
		var oddSignatures = new List<string>();
		float minBlob = 1e9f, maxBlob = -1, maxExtentX = 0, maxExtentY = 0, maxExtentZ = 0, maxCenterOff = 0;
		long blobSum = 0;

		foreach ( var (path, entry) in index.Files.Where( f => f.Key.EndsWith( ".srt", StringComparison.OrdinalIgnoreCase ) ) )
		{
			files++;
			SrtTree t;
			try { t = SrtTree.Parse( entry.Bundle.Read( entry ) ); }
			catch ( Exception ex ) { bad++; Bump( failures, ex.Message[..Math.Min( 70, ex.Message.Length )] ); if ( bad <= 5 ) Console.WriteLine( $"  FAIL {path}: {ex.Message}" ); continue; }

			Bump( signatures, t.Signature );
			if ( t.Signature != "SRT 07.0.0" ) oddSignatures.Add( $"signature {t.Signature}: {path}" );
			Bump( words, t.TrailerWord.ToString() );
			if ( t.File.Chunks.Count != 1 ) chunksOtherThanOne++;
			importsTotal += t.File.Imports.Count;
			foreach ( var imp in t.File.Imports ) Bump( importClasses, imp.ClassName );

			var c = t.File.Chunks[0];
			var tree = Cr2wReader.ReadChunk( t.File, c, out var end );
			Bump( propSizes, (end - c.DataOffset).ToString() );
			if ( end - c.DataOffset > 3 )
			{
				foreach ( var f in tree.Fields ) Bump( propNames, $"{f.Name} : {f.TypeName}" );
				if ( oddExamples.Count < 3 ) oddExamples.Add( $"properties: {path}" );
			}

			minBlob = Math.Min( minBlob, t.BlobSize ); maxBlob = Math.Max( maxBlob, t.BlobSize ); blobSum += t.BlobSize;
			var e = t.Extent;
			maxExtentX = Math.Max( maxExtentX, e.X ); maxExtentY = Math.Max( maxExtentY, e.Y ); maxExtentZ = Math.Max( maxExtentZ, e.Z );
			maxCenterOff = Math.Max( maxCenterOff, Math.Max( Math.Abs( t.BoundsMin.X + t.BoundsMax.X ) / 2, Math.Max( Math.Abs( t.BoundsMin.Y + t.BoundsMax.Y ) / 2, Math.Abs( t.BoundsMin.Z + t.BoundsMax.Z ) / 2 ) ) );
		}

		Console.WriteLine( $".srt {files} files: parsed {files - bad}, failed {bad}; files whose chunk count != 1: {chunksOtherThanOne}" );
		foreach ( var (k, n) in failures.OrderByDescending( x => x.Value ).Take( 5 ) ) Console.WriteLine( $"  fail {n}  {k}" );
		foreach ( var (k, n) in propSizes ) Console.WriteLine( $"  chunk 0 property list: {k} bytes in {n} files" );
		foreach ( var (k, n) in propNames ) Console.WriteLine( $"  property on CSRTBaseTree: {k} in {n} files" );
		foreach ( var (k, n) in signatures ) Console.WriteLine( $"  signature '{k}': {n}" );
		foreach ( var e in oddSignatures.Concat( oddExamples ) ) Console.WriteLine( $"  odd: {e}" );
		foreach ( var (k, n) in words ) Console.WriteLine( $"  u32 after the bounds '{k}': {n}" );
		Console.WriteLine( $"blob size {minBlob:F0}..{maxBlob:F0} bytes (mean {blobSum / Math.Max( 1, files - bad ):F0})" );
		Console.WriteLine( $"largest bounds extent: X {maxExtentX:F2} Y {maxExtentY:F2} Z {maxExtentZ:F2}; largest |bounds centre| component {maxCenterOff:F3}" );
		Console.WriteLine( $"imports: {importsTotal} total" );
		foreach ( var (k, n) in importClasses.OrderByDescending( x => x.Value ) ) Console.WriteLine( $"  {n,8}  {k}" );
		return 0;
	}
}
