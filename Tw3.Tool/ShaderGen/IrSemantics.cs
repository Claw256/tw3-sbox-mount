using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Tw3.Archive;
using Tw3.CR2W;

// IrSemantics: scalar semantics of the IR / DXIL operations (shared by the interpreter and the tracer's constant folding).
internal static class IrSemantics
{
	internal static float Fl( double d ) => (float)d;

	internal static double B( bool b ) => b ? 1.0 : 0.0;

	internal static readonly Dictionary<string, string> DxNames = new()
	{
		["FAbs"] = "abs", ["Saturate"] = "sat", ["Cos"] = "cos", ["Sin"] = "sin", ["Tan"] = "tan", ["Acos"] = "acos", ["Asin"] = "asin", ["Atan"] = "atan",
		["Hcos"] = "cosh", ["Hsin"] = "sinh", ["Htan"] = "tanh", ["Exp"] = "exp2", ["Frc"] = "frac", ["Log"] = "log2", ["Sqrt"] = "sqrt", ["Rsqrt"] = "rsqrt",
		["Round_ne"] = "round", ["Round_ni"] = "floor", ["Round_pi"] = "ceil", ["Round_z"] = "ftrunc", ["FMax"] = "max", ["FMin"] = "min",
		["IMax"] = "imax", ["IMin"] = "imin", ["UMax"] = "umax", ["UMin"] = "umin", ["FMad"] = "fmad", ["Fma"] = "fma", ["IMad"] = "imad", ["UMad"] = "umad",
		["Dot2"] = "dot2", ["Dot3"] = "dot3", ["Dot4"] = "dot4", ["Countbits"] = "countbits", ["FirstbitLo"] = "firstbitlo", ["FirstbitHi"] = "firstbithi", ["Bfrev"] = "bfrev",
		["DerivCoarseX"] = "ddx", ["DerivCoarseY"] = "ddy", ["DerivFineX"] = "ddx", ["DerivFineY"] = "ddy",
	};

	internal static readonly Dictionary<int, string> DxOps = new()
	{
		[6] = "abs", [7] = "sat", [12] = "cos", [13] = "sin", [14] = "tan", [15] = "acos", [16] = "asin", [17] = "atan", [18] = "cosh", [19] = "sinh", [20] = "tanh",
		[21] = "exp2", [22] = "frac", [23] = "log2", [24] = "sqrt", [25] = "rsqrt", [26] = "round", [27] = "floor", [28] = "ceil", [29] = "ftrunc", [30] = "bfrev",
		[35] = "max", [36] = "min", [37] = "imax", [38] = "imin", [39] = "umax", [40] = "umin", [46] = "fmad", [47] = "fma", [48] = "imad", [49] = "umad",
		[54] = "dot2", [55] = "dot3", [56] = "dot4",
	};

	internal static double Sem( string op, double[] a )
	{
		float F0() => (float)a[0];
		float F1() => (float)a[1];
		switch ( op )
		{
			case "fadd": return Fl( F0() + F1() );
			case "fsub": return Fl( F0() - F1() );
			case "fmul": return Fl( F0() * F1() );
			case "fdiv": return Fl( F0() / F1() );
			case "frem": return Fl( F0() % F1() );
			case "neg": return Fl( -F0() );
			case "pow": return Fl( MathF.Pow( F0(), F1() ) );
			case "sat": { var x = F0(); return float.IsNaN( x ) ? 0 : Math.Min( Math.Max( x, 0f ), 1f ); }
			case "abs": return Fl( MathF.Abs( F0() ) );
			case "sqrt": return Fl( MathF.Sqrt( F0() ) );
			case "rsqrt": return Fl( 1f / MathF.Sqrt( F0() ) );
			case "exp2": return Fl( MathF.Pow( 2f, F0() ) );
			case "log2": return Fl( MathF.Log2( F0() ) );
			case "frac": return Fl( F0() - MathF.Floor( F0() ) );
			case "floor": return Fl( MathF.Floor( F0() ) );
			case "ceil": return Fl( MathF.Ceiling( F0() ) );
			case "ftrunc": return Fl( MathF.Truncate( F0() ) );
			case "round": return Fl( MathF.Round( F0(), MidpointRounding.ToEven ) );
			case "sin": return Fl( MathF.Sin( F0() ) );
			case "cos": return Fl( MathF.Cos( F0() ) );
			case "tan": return Fl( MathF.Tan( F0() ) );
			case "asin": return Fl( MathF.Asin( F0() ) );
			case "acos": return Fl( MathF.Acos( F0() ) );
			case "atan": return Fl( MathF.Atan( F0() ) );
			case "sinh": return Fl( MathF.Sinh( F0() ) );
			case "cosh": return Fl( MathF.Cosh( F0() ) );
			case "tanh": return Fl( MathF.Tanh( F0() ) );
			case "max": return float.IsNaN( F0() ) ? a[1] : float.IsNaN( F1() ) ? a[0] : Fl( MathF.Max( F0(), F1() ) );
			case "min": return float.IsNaN( F0() ) ? a[1] : float.IsNaN( F1() ) ? a[0] : Fl( MathF.Min( F0(), F1() ) );
			case "fmad": return Fl( Fl( F0() * F1() ) + (float)a[2] );
			case "fma": return Fl( MathF.FusedMultiplyAdd( F0(), F1(), (float)a[2] ) );
			case "dot2": return Fl( Fl( F0() * (float)a[2] ) + Fl( F1() * (float)a[3] ) );
			case "dot3": return Fl( Fl( Fl( F0() * (float)a[3] ) + Fl( F1() * (float)a[4] ) ) + Fl( (float)a[2] * (float)a[5] ) );
			case "dot4": return Fl( Fl( Fl( Fl( F0() * (float)a[4] ) + Fl( F1() * (float)a[5] ) ) + Fl( (float)a[2] * (float)a[6] ) ) + Fl( (float)a[3] * (float)a[7] ) );
			case "select": return a[0] != 0 ? a[1] : a[2];
			case "olt": return B( F0() < F1() );
			case "ogt": return B( F0() > F1() );
			case "oge": return B( F0() >= F1() );
			case "ole": return B( F0() <= F1() );
			case "oeq": return B( F0() == F1() );
			case "one": return B( F0() != F1() && !float.IsNaN( F0() ) && !float.IsNaN( F1() ) );
			case "ord": return B( !float.IsNaN( F0() ) && !float.IsNaN( F1() ) );
			case "uno": return B( float.IsNaN( F0() ) || float.IsNaN( F1() ) );
			case "ult": return B( !( F0() >= F1() ) );
			case "ugt": return B( !( F0() <= F1() ) );
			case "uge": return B( !( F0() < F1() ) );
			case "ule": return B( !( F0() > F1() ) );
			case "ueq": return B( !( F0() != F1() ) );
			case "une": return B( F0() != F1() || float.IsNaN( F0() ) || float.IsNaN( F1() ) );
			case "i:eq": return B( (long)a[0] == (long)a[1] );
			case "i:ne": return B( (long)a[0] != (long)a[1] );
			case "i:slt": return B( (int)(long)a[0] < (int)(long)a[1] );
			case "i:sle": return B( (int)(long)a[0] <= (int)(long)a[1] );
			case "i:sgt": return B( (int)(long)a[0] > (int)(long)a[1] );
			case "i:sge": return B( (int)(long)a[0] >= (int)(long)a[1] );
			case "i:ult": return B( (uint)(long)a[0] < (uint)(long)a[1] );
			case "i:ule": return B( (uint)(long)a[0] <= (uint)(long)a[1] );
			case "i:ugt": return B( (uint)(long)a[0] > (uint)(long)a[1] );
			case "i:uge": return B( (uint)(long)a[0] >= (uint)(long)a[1] );
			case "add": return (int)unchecked( (int)(long)a[0] + (int)(long)a[1] );
			case "sub": return (int)unchecked( (int)(long)a[0] - (int)(long)a[1] );
			case "mul": return (int)unchecked( (int)(long)a[0] * (int)(long)a[1] );
			case "sdiv": return (int)(long)a[1] == 0 ? 0 : (int)unchecked( (int)(long)a[0] / (int)(long)a[1] );
			case "udiv": return (uint)(long)a[1] == 0 ? 0 : (int)unchecked( (uint)(long)a[0] / (uint)(long)a[1] );
			case "srem": return (int)(long)a[1] == 0 ? 0 : (int)unchecked( (int)(long)a[0] % (int)(long)a[1] );
			case "urem": return (uint)(long)a[1] == 0 ? 0 : (int)unchecked( (uint)(long)a[0] % (uint)(long)a[1] );
			case "and": return (int)( (int)(long)a[0] & (int)(long)a[1] );
			case "or": return (int)( (int)(long)a[0] | (int)(long)a[1] );
			case "xor": return (int)( (int)(long)a[0] ^ (int)(long)a[1] );
			case "shl": return (int)unchecked( (int)(long)a[0] << ( (int)(long)a[1] & 31 ) );
			case "lshr": return (int)unchecked( (uint)(long)a[0] >> ( (int)(long)a[1] & 31 ) );
			case "ashr": return (int)unchecked( (int)(long)a[0] >> ( (int)(long)a[1] & 31 ) );
			case "imax": return Math.Max( (int)(long)a[0], (int)(long)a[1] );
			case "imin": return Math.Min( (int)(long)a[0], (int)(long)a[1] );
			case "umax": return Math.Max( (uint)(long)a[0], (uint)(long)a[1] );
			case "umin": return Math.Min( (uint)(long)a[0], (uint)(long)a[1] );
			case "imad": return (int)unchecked( (int)(long)a[0] * (int)(long)a[1] + (int)(long)a[2] );
			case "umad": return (int)unchecked( (uint)(long)a[0] * (uint)(long)a[1] + (uint)(long)a[2] );
			case "countbits": return BitOperations.PopCount( (uint)(long)a[0] );
			case "firstbitlo": { var v = (uint)(long)a[0]; return v == 0 ? -1 : BitOperations.TrailingZeroCount( v ); }
			case "firstbithi": { var v = (uint)(long)a[0]; return v == 0 ? -1 : 31 - BitOperations.LeadingZeroCount( v ); }
			case "bfrev": { uint v = (uint)(long)a[0], r = 0; for ( int i = 0; i < 32; i++ ) { r = ( r << 1 ) | ( v & 1 ); v >>= 1; } return (int)r; }
			case "uitofp": return Fl( (float)(uint)(long)a[0] );
			case "sitofp": return Fl( (float)(int)(long)a[0] );
			case "fptosi": { var x = F0(); return float.IsNaN( x ) ? 0 : (int)Math.Clamp( MathF.Truncate( x ), int.MinValue, int.MaxValue ); }
			case "fptoui": { var x = F0(); return float.IsNaN( x ) ? 0 : (int)(uint)Math.Clamp( MathF.Truncate( x ), 0f, uint.MaxValue ); }
			case "f2bits": return BitConverter.SingleToInt32Bits( F0() );
			case "bits2f": return Fl( BitConverter.Int32BitsToSingle( (int)(long)a[0] ) );
			case "zext": return a[0] < 0 ? (double)(uint)(long)a[0] : a[0];
			case "sext": case "trunc": case "mov": return a[0];
		}
		return double.NaN;
	}

	internal static string CmpOp( IrInstruction i ) => i.Op == "icmp" ? "i:" + i.Pred : i.Pred;
}
