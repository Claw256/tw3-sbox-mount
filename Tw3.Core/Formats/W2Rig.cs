using Tw3.CR2W;

namespace Tw3.Formats;

using Quaternion = System.Numerics.Quaternion;
using Vector3 = System.Numerics.Vector3;

/// <summary>A bone's bind pose relative to its parent, as stored in the rig (a 48-byte transform: translation, rotation quaternion, scale; each padded to four floats).</summary>
public readonly record struct RigTransform( Vector3 Translation, Quaternion Rotation, Vector3 Scale );

/// <summary>
/// A cooked <c>.w2rig</c> (CSkeleton): <c>bones</c> (names), <c>parentIndices</c> (-1 for the root), and after the properties one 48-byte local bind transform per bone.
/// Layout checked on all rigs by <c>Tw3.Tool rig-sweep</c> (see docs\FORMATS.md).
/// </summary>
public sealed class W2Rig
{
	public IReadOnlyList<string> BoneNames { get; }
	public IReadOnlyList<int> Parents { get; }
	public IReadOnlyList<RigTransform> LocalBind { get; }

	W2Rig( List<string> names, List<int> parents, List<RigTransform> bind )
	{
		BoneNames = names;
		Parents = parents;
		LocalBind = bind;
	}

	public static W2Rig Parse( byte[] data )
	{
		var file = Cr2wFile.Parse( data );
		if ( file.Chunks.Count == 0 || file.Chunks[0].TypeName != "CSkeleton" )
			throw new InvalidDataException( "not a CSkeleton" );

		var skeleton = Cr2wReader.ReadChunk( file, file.Chunks[0], out var end );
		var bones = skeleton.Get<Cr2wArray>( "bones" ) ?? throw new InvalidDataException( "rig has no bones" );
		var names = new List<string>();
		foreach ( var item in bones.Items )
		{
			var bone = (Cr2wStruct)item;
			names.Add( (bone.Get( "name" ) as Cr2wScalar)?.Text ?? (bone.Get( "nameAsCName" ) as Cr2wScalar)?.Text ?? "" );
		}

		var parents = new List<int>();
		if ( skeleton.Get<Cr2wArray>( "parentIndices" ) is { } parentArray )
			foreach ( var item in parentArray.Items )
				parents.Add( (int)((Cr2wScalar)item).Integer );

		if ( parents.Count != names.Count )
			throw new InvalidDataException( $"rig has {names.Count} bones but {parents.Count} parents" );

		var chunkEnd = file.Chunks[0].DataOffset + file.Chunks[0].DataSize;
		if ( chunkEnd - end != names.Count * 48 )
			throw new InvalidDataException( $"rig bind pose is {chunkEnd - end} bytes, expected {names.Count * 48}" );

		var bind = new List<RigTransform>();
		for ( var i = 0; i < names.Count; i++ )
		{
			var f = new float[12];
			for ( var k = 0; k < 12; k++ )
				f[k] = BitConverter.ToSingle( file.Data, end + i * 48 + k * 4 );
			bind.Add( new RigTransform( new Vector3( f[0], f[1], f[2] ), new Quaternion( f[4], f[5], f[6], f[7] ), new Vector3( f[8], f[9], f[10] ) ) );
		}

		return new W2Rig( names, parents, bind );
	}

	/// <summary>Bone indices ordered so that every bone comes after its parent (the rig file does not always list parents first), keeping the file order otherwise.</summary>
	public int[] ParentFirstOrder()
	{
		var order = new List<int>( BoneNames.Count );
		var seen = new bool[BoneNames.Count];

		void Visit( int i, int depth )
		{
			if ( seen[i] )
				return;

			seen[i] = true;
			if ( Parents[i] >= 0 && Parents[i] < seen.Length && depth < seen.Length )
				Visit( Parents[i], depth + 1 );

			order.Add( i );
		}

		for ( var i = 0; i < seen.Length; i++ )
			Visit( i, 0 );

		return order.ToArray();
	}

	/// <summary>Model-space (bind pose) matrix of every bone: local scale, rotation, translation, then the parent's matrix (row-vector convention).</summary>
	public System.Numerics.Matrix4x4[] ModelBind()
	{
		var result = new System.Numerics.Matrix4x4[BoneNames.Count];
		var done = new bool[result.Length];

		// A parent can come after its child in the file, so resolve parents first (depth is bounded to stop a cycle).
		System.Numerics.Matrix4x4 Resolve( int i, int depth )
		{
			if ( done[i] )
				return result[i];

			var t = LocalBind[i];
			var local = System.Numerics.Matrix4x4.CreateScale( t.Scale ) * System.Numerics.Matrix4x4.CreateFromQuaternion( t.Rotation ) * System.Numerics.Matrix4x4.CreateTranslation( t.Translation );
			var parent = Parents[i];
			result[i] = parent >= 0 && parent < result.Length && parent != i && depth < result.Length ? local * Resolve( parent, depth + 1 ) : local;
			done[i] = true;
			return result[i];
		}

		for ( var i = 0; i < result.Length; i++ )
			Resolve( i, 0 );

		return result;
	}
}
