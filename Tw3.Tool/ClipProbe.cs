using System.Numerics;
using Tw3.Archive;
using Tw3.Formats;

/// <summary>
/// Clip data (docs\CLIPDATA.md). <c>clip-write &lt;set path&gt; &lt;out.clips&gt;</c> writes the binary of a <c>.w2anims</c> set; <c>clip-verify &lt;set path&gt; &lt;file.clips&gt; [count]</c>
/// re-reads that file and compares its poses with a fresh W2Anims decode of the first <c>count</c> clips (default 5), at several frames of each.
/// </summary>
static class ClipProbe
{
	const string Bundles = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles";
	const float MetresToInches = 39.3700787f;

	public static int Run( string[] args )
	{
		switch ( args[0] )
		{
			case "clip-write":
				if ( args.Length < 3 ) break;
				return Write( args[1], args[2] );
			case "clip-verify":
				if ( args.Length < 3 ) break;
				return Verify( args[1], args[2], args.Length > 3 ? int.Parse( args[3] ) : 5 );
		}

		Console.WriteLine( "usage: clip-write <set path> <out.clips> | clip-verify <set path> <file.clips> [count]" );
		return 2;
	}

	static int Write( string setPath, string outPath )
	{
		using var index = BundleIndex.Open( Bundles );
		var library = new RigLibrary( index );
		var set = W2Anims.Parse( index.Read( setPath ) );
		string? rigPath = null;
		var bytes = ClipData.Build( set, n => index.Read( $"{setPath}.{n}.buffer" ), frame0 =>
		{
			var pick = library.PickForAnimation( frame0 );
			rigPath = pick.Path;
			return pick.Rig;
		}, Console.WriteLine );

		File.WriteAllBytes( outPath, bytes );
		var parsed = ClipData.Parse( bytes );
		var frames = parsed.Clips.Sum( c => c.FrameCount );
		Console.WriteLine( $"{setPath}: rig {rigPath}, {parsed.BoneNames.Length} bones, {parsed.Clips.Count} clips, {frames} frames, {bytes.Length} bytes -> {outPath}" );
		return 0;
	}

	static int Verify( string setPath, string clipsPath, int count )
	{
		var file = ClipData.Parse( File.ReadAllBytes( clipsPath ) );
		using var index = BundleIndex.Open( Bundles );
		var library = new RigLibrary( index );
		var set = W2Anims.Parse( index.Read( setPath ) );

		// The same selection as ClipData.Build: decodable, bone count of the rig, positive frame step.
		var decoded = new List<(W2Animation Animation, DecodedAnimation Data)>();
		foreach ( var animation in set.Animations.Where( a => a.BoneCount > 0 && a.FrameCount > 0 ) )
		{
			try { decoded.Add( (animation, animation.Decode( n => index.Read( $"{setPath}.{n}.buffer" ) )) ); }
			catch ( InvalidDataException ) { }
			catch ( ArgumentException ) { }
		}

		var first = decoded[0].Data;
		var pick = library.PickForAnimation( Enumerable.Range( 0, first.BoneCount ).Select( b => first.Sample( b, 0 ) ).ToArray() );
		var rig = pick.Rig!;
		var chosen = decoded.Where( d => d.Data.BoneCount == rig.BoneNames.Count && d.Data.NumFrames >= 1 && d.Data.Dt > 0 ).ToList();
		var order = rig.ParentFirstOrder();
		var trajectory = rig.BoneNames.ToList().IndexOf( "Trajectory" );
		Console.WriteLine( $"{setPath}: rig {pick.Path}; file {clipsPath}: {file.Clips.Count} clips, {file.BoneNames.Length} bones; set has {chosen.Count} clips for this rig" );

		var failures = 0;
		var worstAll = 0.0;
		if ( file.BoneNames.Length != order.Length || file.Clips.Count != chosen.Count )
		{
			Console.WriteLine( "  FAIL: bone or clip count differs from the set" );
			failures++;
		}

		for ( var o = 0; o < Math.Min( order.Length, file.BoneNames.Length ); o++ )
		{
			var b = order[o];
			var parent = rig.Parents[b] < 0 ? -1 : Array.IndexOf( order, rig.Parents[b] );
			if ( file.BoneNames[o] != rig.BoneNames[b] || file.Parents[o] != parent )
			{
				Console.WriteLine( $"  FAIL: bone {o} is {file.BoneNames[o]} (parent {file.Parents[o]}), rig has {rig.BoneNames[b]} (parent {parent})" );
				failures++;
			}

			var bind = rig.LocalBind[b];
			var bindPosition = new Vector3( bind.Translation.Y, -bind.Translation.X, bind.Translation.Z ) * MetresToInches;
			var bindRotation = new Quaternion( bind.Rotation.Y, -bind.Rotation.X, bind.Rotation.Z, bind.Rotation.W );
			worstAll = Math.Max( worstAll, MaxDiff( bindPosition, file.BindPosition[o] ) );
			worstAll = Math.Max( worstAll, MaxDiff( bindRotation, file.BindRotation[o] ) );
		}

		for ( var k = 0; k < Math.Min( count, Math.Min( file.Clips.Count, chosen.Count ) ); k++ )
		{
			var clip = file.Clips[k];
			var (animation, data) = chosen[k];
			if ( clip.Name != animation.Name )
			{
				Console.WriteLine( $"  FAIL: clip {k} is {clip.Name}, set has {animation.Name}" );
				failures++;
				continue;
			}

			var n = data.NumFrames;
			var dt = data.Dt;
			var frameList = new SortedSet<int> { 0, 1, n / 3, n / 2, n - 1 }.Where( f => f >= 0 && f < n ).ToList();
			double worstPos = 0, worstRot = 0, worstScale = 0, worstRoot = 0;
			var checks = 0;
			if ( clip.FrameCount != n || clip.Dt != dt || clip.Duration != data.Duration )
			{
				Console.WriteLine( $"  FAIL {clip.Name}: frames {clip.FrameCount}/{n}, dt {clip.Dt}/{dt}, duration {clip.Duration}/{data.Duration}" );
				failures++;
			}

			foreach ( var f in frameList )
			{
				// Independent restatement of AnimLoader.cs lines 84-96 (not a call into ClipData).
				float Time( int frame ) => Math.Min( frame * dt, data.Duration );
				Vector3 Trajectory( int frame ) => data.Sample( trajectory, Time( frame ) ).Translation;

				for ( var o = 0; o < order.Length; o++ )
				{
					var b = order[o];
					var bone = data.Sample( b, Time( f ) );
					var local = rig.LocalBind[b];
					var animated = rig.Parents[b] >= 0;
					var translation = animated && data.Positions[b].Values.Length > 0 ? bone.Translation : local.Translation;
					var rotation = animated && data.Orientations[b].Values.Length > 0 ? bone.Rotation : local.Rotation;
					if ( animated && trajectory >= 0 && b != trajectory && rig.Parents[b] >= 0 && rig.Parents[rig.Parents[b]] < 0 && data.Positions[trajectory].Values.Length > 1 )
						translation -= Trajectory( f );

					var expectedPosition = new Vector3( translation.Y, -translation.X, translation.Z ) * MetresToInches;
					var expectedRotation = new Quaternion( rotation.Y, -rotation.X, rotation.Z, rotation.W );
					var p = (f * order.Length + o) * 3;
					var q = (f * order.Length + o) * 4;
					var filePosition = new Vector3( clip.Positions[p], clip.Positions[p + 1], clip.Positions[p + 2] );
					var fileRotation = new Quaternion( clip.Rotations[q], clip.Rotations[q + 1], clip.Rotations[q + 2], clip.Rotations[q + 3] );
					worstPos = Math.Max( worstPos, MaxDiff( expectedPosition, filePosition ) );
					worstRot = Math.Max( worstRot, MaxDiff( expectedRotation, fileRotation ) );
					if ( clip.Scales is not null )
					{
						var s = bone.Scale;
						worstScale = Math.Max( worstScale, MaxDiff( s, new Vector3( clip.Scales[p], clip.Scales[p + 1], clip.Scales[p + 2] ) ) );
					}

					checks++;
				}

				if ( clip.RootDelta is not null )
				{
					// Frame 0 is zero; later frames are the Trajectory's change since the frame before.
					var expected = f == 0 ? Vector3.Zero
						: new Vector3( Trajectory( f ).Y, -Trajectory( f ).X, Trajectory( f ).Z ) * MetresToInches
						- new Vector3( Trajectory( f - 1 ).Y, -Trajectory( f - 1 ).X, Trajectory( f - 1 ).Z ) * MetresToInches;
					var fileDelta = new Vector3( clip.RootDelta[f * 3], clip.RootDelta[f * 3 + 1], clip.RootDelta[f * 3 + 2] );
					worstRoot = Math.Max( worstRoot, MaxDiff( expected, fileDelta ) );
				}
			}

			var worst = Math.Max( Math.Max( worstPos, worstRot ), Math.Max( worstScale, worstRoot ) );
			worstAll = Math.Max( worstAll, worst );
			Console.WriteLine( $"  {clip.Name}: {frameList.Count} frames {string.Join( ",", frameList )} x {order.Length} bones ({checks} poses), dt {dt:F4}, root {(clip.RootDelta is null ? "none" : "yes")}, scale {(clip.Scales is null ? "none" : "yes")}: max abs error position {worstPos:E2} in, rotation {worstRot:E2}, scale {worstScale:E2}, root {worstRoot:E2}" );
			if ( worst > 1e-5 )
				failures++;
		}

		// Summary over every clip of the file: flags, and how far each root-delta track closes over one loop (sum of its deltas).
		var withScale = file.Clips.Count( c => c.Scales is not null );
		var withRoot = file.Clips.Count( c => c.RootDelta is not null );
		var frameTotal = file.Clips.Sum( c => (long)c.FrameCount );
		// Implied root speed of each clip with a root track: the sum of its deltas (the displacement of one loop) over its duration. Metres per second.
		var speeds = new List<double>();
		foreach ( var c in file.Clips.Where( c => c.RootDelta is not null && c.Duration > 0 ) )
		{
			var sum = Vector3.Zero;
			for ( var f = 0; f < c.FrameCount; f++ )
				sum += new Vector3( c.RootDelta![f * 3], c.RootDelta[f * 3 + 1], c.RootDelta[f * 3 + 2] );
			speeds.Add( sum.Length() / c.Duration / MetresToInches );
		}

		speeds.Sort();
		var speedText = speeds.Count == 0 ? "none" : $"min {speeds[0]:F2}, median {speeds[speeds.Count / 2]:F2}, max {speeds[^1]:F2} m/s";
		Console.WriteLine( $"file summary: {file.Clips.Count} clips, {frameTotal} frames, scale flag on {withScale}, root delta on {withRoot}, implied root speed {speedText}" );
		Console.WriteLine( $"checked {Math.Min( count, chosen.Count )} clips; worst abs error over all checks {worstAll:E3}; {(failures == 0 ? "PASS" : $"{failures} FAILURES")}" );
		return failures == 0 ? 0 : 1;
	}

	static double MaxDiff( Vector3 a, Vector3 b ) => Math.Max( Math.Abs( a.X - b.X ), Math.Max( Math.Abs( a.Y - b.Y ), Math.Abs( a.Z - b.Z ) ) );

	static double MaxDiff( Quaternion a, Quaternion b ) => Math.Max( Math.Max( Math.Abs( a.X - b.X ), Math.Abs( a.Y - b.Y ) ), Math.Max( Math.Abs( a.Z - b.Z ), Math.Abs( a.W - b.W ) ) );
}
