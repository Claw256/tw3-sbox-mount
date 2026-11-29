using System.Runtime.InteropServices;
using System.Text;

namespace Tw3.ShaderGen;

/// <summary>
/// In-process DXIL/DXBC disassembler backed by <c>dxcompiler.dll</c> via COM (<c>IDxcCompiler3::Disassemble</c>).
/// Probes the host process directory, s&amp;box <c>bin/win64</c>, The Witcher 3 <c>bin/x64_dx12</c>, and the default loader search path.
/// </summary>
public static unsafe class DxcDisassembler
{
	static readonly Guid ClsidDxcCompiler = new( "73e22d93-e6ce-47f3-b5bf-f0664f39c1b0" );
	static readonly Guid IidIDxcCompiler3 = new( "228b4687-5a6a-4730-900c-9702b2203f54" );
	static readonly Guid IidIDxcResult = new( "58346cda-dde7-4497-9461-6f87af5e0659" );

	static readonly object LoadLock = new();
	static IntPtr _libraryHandle;
	static IntPtr _dxcCreateInstancePtr;
	static bool _probedWithoutRoot;
	static string? _loadedPath;

	[StructLayout( LayoutKind.Sequential )]
	struct DxcBuffer
	{
		public IntPtr Ptr;
		public nuint Size;
		public uint Encoding;
	}

	/// <summary>Path of the loaded <c>dxcompiler.dll</c>, if successfully loaded.</summary>
	public static string? LoadedLibraryPath => _loadedPath;

	/// <summary>Returns true if <c>dxcompiler.dll</c> can be loaded and exports <c>DxcCreateInstance</c>.</summary>
	public static bool IsAvailable( string? tw3Root = null ) => EnsureLoaded( tw3Root ) != IntPtr.Zero;

	/// <summary>
	/// Disassembles a DXIL container or bitcode buffer into LLVM/DXIL assembly text, or returns <c>null</c>
	/// if <c>dxcompiler.dll</c> is unavailable or disassembly fails.
	/// </summary>
	public static string? Disassemble( ReadOnlySpan<byte> dxbc, string? tw3Root = null )
	{
		if ( dxbc.IsEmpty )
			return null;

		var createPtr = EnsureLoaded( tw3Root );
		if ( createPtr == IntPtr.Zero )
			return null;

		IntPtr compiler = IntPtr.Zero;
		IntPtr result = IntPtr.Zero;
		IntPtr blob = IntPtr.Zero;

		try
		{
			var dxcCreateInstance = (delegate* unmanaged[Stdcall]<Guid*, Guid*, IntPtr*, int>)createPtr;
			var clsid = ClsidDxcCompiler;
			var iidCompiler = IidIDxcCompiler3;
			var hr = dxcCreateInstance( &clsid, &iidCompiler, &compiler );
			if ( hr < 0 || compiler == IntPtr.Zero )
				return null;

			fixed ( byte* pData = dxbc )
			{
				var buffer = new DxcBuffer
				{
					Ptr = (IntPtr)pData,
					Size = (nuint)dxbc.Length,
					Encoding = 0
				};

				// IDxcCompiler3::Disassemble is vtable slot 4 (IUnknown: 0-2, Compile: 3, Disassemble: 4)
				var vtable = *(IntPtr**)compiler;
				var disassemble = (delegate* unmanaged[Stdcall]<IntPtr, DxcBuffer*, Guid*, IntPtr*, int>)vtable[4];
				var iidResult = IidIDxcResult;
				hr = disassemble( compiler, &buffer, &iidResult, &result );
				if ( hr < 0 || result == IntPtr.Zero )
					return null;
			}

			// IDxcResult inherits IDxcOperationResult: GetStatus = slot 3, GetResult = slot 4
			var resultVtable = *(IntPtr**)result;
			var getStatus = (delegate* unmanaged[Stdcall]<IntPtr, int*, int>)resultVtable[3];
			int status = 0;
			hr = getStatus( result, &status );
			if ( hr < 0 || status < 0 )
				return null;

			var getResult = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)resultVtable[4];
			hr = getResult( result, &blob );
			if ( hr < 0 || blob == IntPtr.Zero )
				return null;

			// IDxcBlob: GetBufferPointer = slot 3, GetBufferSize = slot 4
			var blobVtable = *(IntPtr**)blob;
			var getBufferPointer = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr>)blobVtable[3];
			var getBufferSize = (delegate* unmanaged[Stdcall]<IntPtr, nuint>)blobVtable[4];

			var textPtr = getBufferPointer( blob );
			var textSize = getBufferSize( blob );
			if ( textPtr == IntPtr.Zero || textSize == 0 || textSize > int.MaxValue )
				return null;

			var span = new ReadOnlySpan<byte>( (void*)textPtr, (int)textSize );
			return DecodeDisassembly( span );
		}
		catch
		{
			return null;
		}
		finally
		{
			ReleaseCom( blob );
			ReleaseCom( result );
			ReleaseCom( compiler );
		}
	}

	static string DecodeDisassembly( ReadOnlySpan<byte> bytes )
	{
		// UTF-16 LE BOM
		if ( bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE )
		{
			var utf16 = bytes[2..];
			while ( utf16.Length >= 2 && utf16[^1] == 0 && utf16[^2] == 0 )
				utf16 = utf16[..^2];
			return Encoding.Unicode.GetString( utf16 );
		}

		// UTF-8 BOM
		if ( bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF )
			bytes = bytes[3..];

		while ( !bytes.IsEmpty && bytes[^1] == 0 )
			bytes = bytes[..^1];

		return Encoding.UTF8.GetString( bytes );
	}

	static void ReleaseCom( IntPtr ptr )
	{
		if ( ptr == IntPtr.Zero )
			return;

		var vtable = *(IntPtr**)ptr;
		var release = (delegate* unmanaged[Stdcall]<IntPtr, uint>)vtable[2];
		release( ptr );
	}

	static IntPtr EnsureLoaded( string? tw3Root )
	{
		var existing = Volatile.Read( ref _dxcCreateInstancePtr );
		if ( existing != IntPtr.Zero )
			return existing;

		lock ( LoadLock )
		{
			if ( _dxcCreateInstancePtr != IntPtr.Zero )
				return _dxcCreateInstancePtr;

			// If we already probed without tw3Root and still have no tw3Root, avoid repeated disk probing.
			if ( _probedWithoutRoot && string.IsNullOrWhiteSpace( tw3Root ) )
				return IntPtr.Zero;

			foreach ( var candidate in CandidatePaths( tw3Root ) )
			{
				if ( !File.Exists( candidate ) )
					continue;

				if ( TryLoadFromPath( candidate, out var proc ) )
				{
					_loadedPath = candidate;
					Volatile.Write( ref _dxcCreateInstancePtr, proc );
					return proc;
				}
			}

			// Fallback: OS default DLL search path
			if ( TryLoadFromPath( "dxcompiler.dll", out var defaultProc ) )
			{
				_loadedPath = "dxcompiler.dll";
				Volatile.Write( ref _dxcCreateInstancePtr, defaultProc );
				return defaultProc;
			}

			if ( string.IsNullOrWhiteSpace( tw3Root ) )
				_probedWithoutRoot = true;

			return IntPtr.Zero;
		}
	}

	static bool TryLoadFromPath( string path, out IntPtr dxcCreateInstance )
	{
		dxcCreateInstance = IntPtr.Zero;
		if ( !NativeLibrary.TryLoad( path, out var handle ) )
			return false;

		if ( NativeLibrary.TryGetExport( handle, "DxcCreateInstance", out var proc ) && proc != IntPtr.Zero )
		{
			_libraryHandle = handle;
			dxcCreateInstance = proc;
			return true;
		}

		NativeLibrary.Free( handle );
		return false;
	}

	static IEnumerable<string> CandidatePaths( string? tw3Root )
	{
		var seen = new HashSet<string>( StringComparer.OrdinalIgnoreCase );

		static string? SafeFullPath( string path )
		{
			try { return Path.GetFullPath( path ); }
			catch { return null; }
		}

		// 1. AppContext.BaseDirectory
		if ( SafeFullPath( Path.Combine( AppContext.BaseDirectory, "dxcompiler.dll" ) ) is { } baseDir && seen.Add( baseDir ) )
			yield return baseDir;

		// 2. s&box bin/win64 relative to this assembly (mounts/Witcher3/<dll> -> ../../bin/win64/dxcompiler.dll)
		var asmLocation = typeof( DxcDisassembler ).Assembly.Location;
		if ( !string.IsNullOrEmpty( asmLocation ) )
		{
			var asmDir = Path.GetDirectoryName( asmLocation );
			if ( !string.IsNullOrEmpty( asmDir ) )
			{
				if ( SafeFullPath( Path.Combine( asmDir, "dxcompiler.dll" ) ) is { } nextToAsm && seen.Add( nextToAsm ) )
					yield return nextToAsm;

				if ( SafeFullPath( Path.Combine( asmDir, "..", "..", "bin", "win64", "dxcompiler.dll" ) ) is { } sboxFromAsm && seen.Add( sboxFromAsm ) )
					yield return sboxFromAsm;
			}
		}

		// 3. s&box bin/win64 relative to current directory and AppContext.BaseDirectory
		if ( SafeFullPath( Path.Combine( Environment.CurrentDirectory, "bin", "win64", "dxcompiler.dll" ) ) is { } sboxFromCwd && seen.Add( sboxFromCwd ) )
			yield return sboxFromCwd;

		if ( SafeFullPath( Path.Combine( AppContext.BaseDirectory, "..", "..", "bin", "win64", "dxcompiler.dll" ) ) is { } sboxFromBase && seen.Add( sboxFromBase ) )
			yield return sboxFromBase;

		// 4. The Witcher 3 install (<tw3Root>/bin/x64_dx12/dxcompiler.dll)
		if ( !string.IsNullOrWhiteSpace( tw3Root ) )
		{
			if ( SafeFullPath( Path.Combine( tw3Root, "bin", "x64_dx12", "dxcompiler.dll" ) ) is { } tw3Dxc && seen.Add( tw3Dxc ) )
				yield return tw3Dxc;
		}
	}
}
