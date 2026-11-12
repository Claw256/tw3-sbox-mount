using System.Diagnostics;
using Tw3.Archive;
using Tw3.Formats;

/// <summary>Offline probes for character assembly (CharacterAssembler): the resolved rig, parts, equipment and animation sets of an entity template. See docs\CHARACTERS.md.</summary>
static class CharacterProbe
{
	const string Bundles = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles";

	public static int Run( string[] args )
	{
		switch ( args[0] )
		{
			case "char-show": return Show( args[1], args.Length > 2 ? args[2] : null );
			case "char-sweep": return Sweep( args.Length > 1 ? args[1] : "" );
			default: Console.Error.WriteLine( $"unknown char command {args[0]}" ); return 2;
		}
	}

	static void Bump( Dictionary<string, int> d, string key, int n = 1 ) => d[key] = d.GetValueOrDefault( key ) + n;

	static W2Rig? ReadRig( BundleIndex index, string path )
	{
		if ( !index.TryGet( path, out var e ) )
			return null;
		try { return W2Rig.Parse( e.Bundle.Read( e ) ); }
		catch ( InvalidDataException ) { return null; }
	}

	// Tw3.Tool char-show <entity path> [appearance] - the assembly of one entity: primary rig, parts (skinned ones with how many of their bones the rig has), equipment, animation sets with bone-count compatibility
	static int Show( string path, string? appearance )
	{
		using var index = BundleIndex.Open( Bundles );
		var timer = Stopwatch.StartNew();
		var assembler = new CharacterAssembler( index );
		var a = assembler.Assemble( path, appearance );
		if ( a is null ) { Console.WriteLine( $"{path}: template does not load" ); return 1; }

		Console.WriteLine( $"{a.EntityPath}: appearance '{a.Appearance}' (of {a.Appearances.Count}: {string.Join( ", ", a.Appearances.Take( 12 ) )}{( a.Appearances.Count > 12 ? ", ..." : "" )}), assembled in {timer.ElapsedMilliseconds} ms" );
		var primary = a.Primary;
		var rig = primary is null ? null : ReadRig( index, primary.RigPath );
		Console.WriteLine( primary is null ? "primary rig: none" : $"primary rig: {primary.RigPath} ({primary.ComponentType} '{primary.Component}'), {( rig is null ? "NOT READABLE" : rig.BoneNames.Count + " bones" )}" );
		foreach ( var r in a.Rigs.Where( r => r != primary ) )
			Console.WriteLine( $"  other skeleton: {r.RigPath} ({r.ComponentType} '{r.Component}', parent {r.HasParent}), {( ReadRig( index, r.RigPath )?.BoneNames.Count.ToString() ?? "unreadable" )} bones" );

		Console.WriteLine( $"parts: {a.Parts.Count} ({a.CollapsedSkipped} collapsed by the appearance, {a.Hidden} without DF_IsVisible)" );
		var rigNames = rig is null ? new HashSet<string>() : new HashSet<string>( rig.BoneNames );
		int skinned = 0, rigid = 0;
		foreach ( var p in a.Parts )
		{
			string kind;
			if ( !p.MeshExists ) kind = "MESH MISSING";
			else
			{
				try
				{
					var e = index.Files[p.Mesh];
					var mesh = W2Mesh.Parse( e.Bundle.Read( e ) );
					if ( mesh.IsSkinned && mesh.BoneNames.Count > 0 )
					{
						skinned++;
						var covered = mesh.BoneNames.Count( rigNames.Contains );
						kind = $"skinned {mesh.BoneNames.Count} bones, {covered} in the primary rig";
					}
					else { rigid++; kind = "static"; }
				}
				catch ( Exception ex ) { kind = "mesh unreadable: " + ex.GetType().Name; }
			}

			Console.WriteLine( $"  [{p.Source}] '{p.Name}' {p.Attach}{( p.Visible ? "" : " HIDDEN" )}{( p.AttachmentClass.Length > 0 ? " via " + p.AttachmentClass : "" )}{( p.ParentComponent.Length > 0 ? " to '" + p.ParentComponent + "'" : "" )} {p.Mesh}  -> {kind}" );
		}

		Console.WriteLine( $"  {skinned} skinned, {rigid} static" );
		Console.WriteLine( $"equipment: {a.Items.Count}" );
		foreach ( var i in a.Items )
			Console.WriteLine( $"  {i.Category}: '{i.Item}' equip_template {i.EquipTemplate ?? "-"} -> {i.EntityPath ?? "-"}" );

		Console.WriteLine( $"animation sets: {a.AnimSets.Count}" );
		foreach ( var s in a.AnimSets )
		{
			var info = "missing";
			if ( s.Exists )
			{
				try
				{
					var e = index.Files[s.Path];
					var set = W2Anims.Parse( e.Bundle.Read( e ) );
					var first = set.Animations.FirstOrDefault( x => x.BoneCount > 0 );
					info = first is null ? $"{set.Animations.Count} animations, none with bones" : $"{set.Animations.Count} animations, {first.BoneCount} bones{( rig is not null && first.BoneCount == rig.BoneNames.Count ? " (matches the primary rig)" : "" )}";
					if ( first is not null && rig is not null && first.BoneCount != rig.BoneNames.Count && s.Component == primary?.Component )
					{
						// Bone-prefix hypothesis: the animation's tracks are the first N bones of the primary rig. Frame 0 of the first animation against the rig's local bind translations.
						try
						{
							var data = first.Decode( n => index.Read( $"{s.Path}.{n}.buffer" ) );
							var close = 0;
							for ( var b = 0; b < data.BoneCount && b < rig.BoneNames.Count; b++ )
								if ( ( data.Sample( b, 0 ).Translation - rig.LocalBind[b].Translation ).Length() < 0.02f ) close++;
							info += $"{Environment.NewLine}      prefix test: {close} of {data.BoneCount} bones within 2 cm of the primary rig's bind at frame 0 (names of the primary's last {rig.BoneNames.Count - data.BoneCount} bones: {string.Join( ",", rig.BoneNames.Skip( data.BoneCount ) )})";
						}
						catch ( Exception ex ) { info += " prefix test failed: " + ex.GetType().Name; }

						// Which rigs have the animation's bone count, and how do they differ from the primary rig by bone name?
						foreach ( var cand in index.Files.Keys.Where( k => k.EndsWith( ".w2rig", StringComparison.OrdinalIgnoreCase ) ).Select( k => (Path: k, Rig: ReadRig( index, k )) ).Where( x => x.Rig is not null && x.Rig.BoneNames.Count == first.BoneCount ).Take( 4 ) )
						{
							var missing = rig.BoneNames.Where( n => !cand.Rig!.BoneNames.Contains( n ) ).ToList();
							var extra = cand.Rig!.BoneNames.Where( n => !rig.BoneNames.Contains( n ) ).ToList();
							info += $"{Environment.NewLine}      MISMATCH: rig with {first.BoneCount} bones {cand.Path}: primary has {missing.Count} bones it lacks ({string.Join( ",", missing.Take( 6 ) )}), it has {extra.Count} the primary lacks ({string.Join( ",", extra.Take( 6 ) )}); same prefix order: {rig.BoneNames.Take( first.BoneCount ).SequenceEqual( cand.Rig.BoneNames )}";
						}
					}
				}
				catch ( Exception ex ) { info = "unreadable: " + ex.GetType().Name; }
			}

			Console.WriteLine( $"  [{s.Component}] {s.Path}: {info}" );
		}

		Console.WriteLine( $"behavior slots: {a.Behaviors.Count}: {string.Join( ", ", a.Behaviors.Select( b => b.Instance ) )}" );
		foreach ( var problem in a.Problems )
			Console.WriteLine( $"  PROBLEM: {problem}" );
		return 0;
	}

	// Tw3.Tool char-sweep [path prefix] - CharacterAssembler over every .w2ent: exceptions (must be 0), entities that name a skeleton, whose skeleton file parses, with parts, with animation sets, why the rest do not
	static int Sweep( string prefix )
	{
		using var index = BundleIndex.Open( Bundles );
		var assembler = new CharacterAssembler( index );
		var files = index.Files.Where( f => f.Key.EndsWith( ".w2ent", StringComparison.OrdinalIgnoreCase ) && f.Key.StartsWith( prefix, StringComparison.OrdinalIgnoreCase ) ).Select( f => f.Key ).ToList();
		var timer = Stopwatch.StartNew();
		var rigCache = new Dictionary<string, int>();
		int total = 0, failures = 0, noTemplate = 0, withRig = 0, rigExists = 0, rigParses = 0, withParts = 0, withAnimSets = 0, withSkinnedBodyParts = 0, resolvable = 0;
		int unreadable = 0, missingMesh = 0, itemsTotal = 0, itemsResolved = 0, setsTotal = 0, setsMissing = 0, withEquipment = 0;
		var failureKinds = new Dictionary<string, int>();
		var noRigReasons = new Dictionary<string, int>();
		var rigUse = new Dictionary<string, int>();
		var typeOfPrimary = new Dictionary<string, int>();
		var problems = new Dictionary<string, int>();
		var noRigSamples = new List<string>();
		foreach ( var path in files )
		{
			total++;
			CharacterAssembly? a;
			try { a = assembler.Assemble( path, null ); }
			catch ( Exception ex )
			{
				failures++;
				Bump( failureKinds, ex.GetType().Name + ": " + ( ex.Message.Length > 90 ? ex.Message[..90] : ex.Message ) );
				if ( failures <= 8 ) Console.WriteLine( $"  FAIL {path}: {ex}" );
				continue;
			}

			if ( a is null ) { noTemplate++; continue; }
			if ( a.Unreadable ) { unreadable++; foreach ( var p in a.Problems ) Bump( failureKinds, "unreadable: " + ( p.Length > 100 ? p[..100] : p ) ); continue; }

			if ( a.Primary is null )
			{
				Bump( noRigReasons, a.Rigs.Count == 0 ? "no component names a skeleton" : "skeletons but no primary" );
				if ( noRigSamples.Count < 6 && a.Parts.Count > 0 && path.Contains( "characters/", StringComparison.OrdinalIgnoreCase ) ) noRigSamples.Add( path );
			}
			else
			{
				withRig++;
				Bump( typeOfPrimary, a.Primary.ComponentType );
				if ( a.Primary.RigExists ) rigExists++;
				if ( !rigCache.TryGetValue( a.Primary.RigPath, out var bones ) )
					rigCache[a.Primary.RigPath] = bones = ReadRig( index, a.Primary.RigPath )?.BoneNames.Count ?? -1;

				if ( bones > 0 ) { rigParses++; Bump( rigUse, a.Primary.RigPath ); }
				else Bump( noRigReasons, a.Primary.RigExists ? "rig does not parse" : "rig not in bundles" );
				if ( bones > 0 ) resolvable++;
			}

			if ( a.Parts.Count > 0 ) withParts++;
			if ( a.Parts.Any( p => !p.MeshExists ) ) missingMesh++;
			if ( a.AnimSets.Count > 0 ) withAnimSets++;
			setsTotal += a.AnimSets.Count;
			setsMissing += a.AnimSets.Count( s => !s.Exists );
			if ( a.Items.Count > 0 ) withEquipment++;
			itemsTotal += a.Items.Count;
			itemsResolved += a.Items.Count( i => i.EntityPath is not null );
			foreach ( var p in a.Problems ) Bump( problems, p.Length > 70 ? p[..70] : p );
		}

		Console.WriteLine( $"{total} entities in {timer.ElapsedMilliseconds} ms (item entity stems seen twice: {assembler.DuplicateItemStems})" );
		Console.WriteLine( $"  assembly exceptions: {failures}   template does not load: {noTemplate}   unreadable include chain (reported, not thrown): {unreadable}" );
		foreach ( var (k, n) in failureKinds.OrderByDescending( x => x.Value ).Take( 8 ) ) Console.WriteLine( $"    {n,6}  {k}" );
		Console.WriteLine( $"  name a primary skeleton: {withRig}  (skeleton file in bundles {rigExists}, parses {rigParses})" );
		Console.WriteLine( $"  RESOLVABLE TO A RIG (primary skeleton parses): {resolvable}" );
		foreach ( var (k, n) in typeOfPrimary.OrderByDescending( x => x.Value ) ) Console.WriteLine( $"    primary from {k}: {n}" );
		Console.WriteLine( $"  without a usable rig: {total - noTemplate - unreadable - resolvable} (plus {unreadable} unreadable)" );
		foreach ( var (k, n) in noRigReasons.OrderByDescending( x => x.Value ) ) Console.WriteLine( $"    {n,6}  {k}" );
		foreach ( var s in noRigSamples ) Console.WriteLine( $"    sample without rig, with parts: {s}" );
		Console.WriteLine( $"  with mesh parts: {withParts} (with a missing mesh file: {missingMesh})   with animation sets: {withAnimSets} ({setsTotal} refs, {setsMissing} missing)" );
		Console.WriteLine( $"  with default equipment: {withEquipment}, items {itemsTotal}, resolved to an item entity {itemsResolved}" );
		Console.WriteLine( $"  distinct primary rigs: {rigUse.Count}" );
		foreach ( var (k, n) in rigUse.OrderByDescending( x => x.Value ).Take( 12 ) ) Console.WriteLine( $"    {n,6}  {k} ({rigCache[k]} bones)" );
		foreach ( var (k, n) in problems.OrderByDescending( x => x.Value ).Take( 10 ) ) Console.WriteLine( $"    problem {n,5}  {k}" );
		return failures == 0 ? 0 : 1;
	}
}
