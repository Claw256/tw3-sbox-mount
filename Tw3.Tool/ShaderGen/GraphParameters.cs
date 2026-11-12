using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Tw3.Archive;
using Tw3.CR2W;

// GraphParameters: material parameters of a graph (kind and default) and the naming rules (slug, HLSL-safe names, number literals).
internal sealed class GraphParam
{
	public string Name = "";
	public char Kind = 's';              // s scalar, v vector, c colour, t 2D texture, x cube, a texture array
	public double[] Default = { 1, 1, 1, 1 };
	public bool HasDefault;
}

internal static class GenNaming
{
	internal static Dictionary<string, GraphParam> ReadGenParams( BundleIndex index, string path )
	{
		var res = new Dictionary<string, GraphParam>( StringComparer.Ordinal );
		try
		{
			var file = Cr2wFile.Parse( index.Read( path.Replace( '\\', '/' ) ) );
			foreach ( var c in file.Chunks )
			{
				char kind = c.TypeName switch
				{
					"CMaterialParameterScalar" => 's',
					"CMaterialParameterVector" => 'v',
					"CMaterialParameterColor" => 'c',
					"CMaterialParameterTexture" => 't',
					"CMaterialParameterCube" => 'x',
					"CMaterialParameterTextureArray" => 'a',
					_ => ' ',
				};
				if ( kind == ' ' ) continue;
				var tree = Cr2wReader.ReadChunk( file, c, out _ );
				if ( tree.Get( "parameterName" ) is not Cr2wScalar { Text: { } name } ) continue;
				var p = new GraphParam { Name = name, Kind = kind };
				if ( kind == 's' )
				{
					// an omitted scalar is 1.0 (docs/SHADER_FORMULAS.md section 1 rule 1)
					p.Default = new double[] { 1, 0, 0, 0 };
					if ( tree.Get( "scalar" ) is Cr2wScalar s ) p.Default[0] = s.Real;
					p.HasDefault = true;
				}
				else if ( kind == 'c' )
				{
					p.Default = new double[] { 0, 0, 0, 0 };
					if ( tree.Get( "color" ) is Cr2wStruct col )
					{
						double Ch( string n ) => ( (col.Get( n ) as Cr2wScalar)?.Integer ?? 0 ) / 255.0;
						p.Default = new[] { Ch( "Red" ), Ch( "Green" ), Ch( "Blue" ), Ch( "Alpha" ) };
					}
					p.HasDefault = true;
				}
				else if ( kind == 'v' )
				{
					p.Default = new double[] { 0, 0, 0, 0 };
					foreach ( var f in ( tree as Cr2wStruct )!.Fields )
						if ( f.Name != "parameterName" && f.Value is Cr2wStruct vec )
						{
							double V( string n ) => ( vec.Get( n ) as Cr2wScalar )?.Real ?? 0;
							p.Default = new[] { V( "X" ), V( "Y" ), V( "Z" ), V( "W" ) };
							p.HasDefault = true;
						}
				}
				res[name] = p;
			}
		}
		catch { }
		return res;
	}

	internal static string GenSanitize( string name ) => Regex.Replace( name, "[^A-Za-z0-9]", "_" );

	internal static string GenSlug( string graphPath )
	{
		var p = graphPath.Replace( '/', '\\' );
		if ( p.EndsWith( ".w2mg", StringComparison.OrdinalIgnoreCase ) ) p = p[..^5];
		return Regex.Replace( p.ToLowerInvariant(), "[^a-z0-9]", "_" ).TrimEnd( '_' );
	}

	internal static string GenBaseName( string graphPath, uint tag ) => "tw3_gen_" + GenSlug( graphPath ) + "_" + tag.ToString( "x" );

	internal static string GenNum( double v, char t = 'f' )
	{
		if ( t == 'b' ) return v != 0 ? "true" : "false";
		if ( t == 'i' ) return v < 0 ? "( " + ( (long)v ).ToString( Inv ) + " )" : ( (long)v ).ToString( Inv );
		var f = (float)v;
		if ( float.IsPositiveInfinity( f ) ) return "asfloat( 0x7F800000 )";
		if ( float.IsNegativeInfinity( f ) ) return "asfloat( 0xFF800000 )";
		if ( float.IsNaN( f ) ) return "asfloat( 0x7FC00000 )";
		var s = f.ToString( "R", Inv );
		if ( !s.Contains( '.' ) && !s.Contains( 'E' ) ) s += ".0";
		return f < 0 || s.StartsWith( '-' ) ? "( " + s + " )" : s;
	}

	internal static string GenPlain( double v )
	{
		var s = ( (float)v ).ToString( "R", Inv );
		if ( !s.Contains( '.' ) && !s.Contains( 'E' ) ) s += ".0";
		return s;
	}

	internal static string GenType( char t ) => t == 'i' ? "int" : t == 'b' ? "bool" : "float";

	internal static string GenZero( char t ) => t == 'i' ? "0" : t == 'b' ? "false" : "0.0";
}
