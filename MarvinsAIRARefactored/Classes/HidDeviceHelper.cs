
using System.IO;
using System.Runtime.InteropServices;

using Microsoft.Win32.SafeHandles;

using Windows.Win32;
using Windows.Win32.Storage.FileSystem;

namespace MarvinsAIRARefactored.Classes;

// Minimal raw-HID access, used by the Logitech rev lights component.
//
// Windows splits a multi-interface USB device into one HID "collection" per interface and per report
// size, each with its own device interface path, so talking to a wheel means picking the right
// collection rather than the right device. This helper enumerates every HID collection for a given
// vendor, reports the identifying bits needed to choose one (product id, usage page/usage, report
// lengths), and opens it as a FileStream for report I/O.
//
// Deliberately not a general HID library - it does only what the rev lights need, and it never
// touches a device outside the vendor id it is asked for.
//
// The HID calls come from the CsWin32 bindings in MarvinsAIRARefactored.Win32, but the three SetupAPI
// device-enumeration calls are declared by hand below. CsWin32 refuses to generate those under AnyCPU
// (PInvoke005) because SP_DEVICE_INTERFACE_DETAIL_DATA_W is packed differently on 32- and 64-bit, and
// pinning the shared Win32 project to a single architecture to work around that would be a much bigger
// change than declaring three functions here.

public sealed class HidCollectionInfo
{
	public required string DevicePath { get; init; }
	public required ushort VendorId { get; init; }
	public required ushort ProductId { get; init; }
	public required ushort UsagePage { get; init; }
	public required ushort Usage { get; init; }
	public required int InputReportByteLength { get; init; }
	public required int OutputReportByteLength { get; init; }

	// The sibling collections of one USB interface share a device path up to the "&col" suffix
	// Windows appends per top-level collection. Grouping on that stem keeps, say, the HID++ short,
	// long, and very-long collections of interface 0 together and apart from interface 1's.
	public string GroupStem
	{
		get
		{
			var index = DevicePath.IndexOf( "&col", StringComparison.OrdinalIgnoreCase );

			return ( index > 0 ) ? DevicePath[ ..index ] : DevicePath;
		}
	}

	public bool PathContains( string fragment ) => DevicePath.Contains( fragment, StringComparison.OrdinalIgnoreCase );
}

public static partial class HidDeviceHelper
{
	private const uint GenericRead = 0x80000000;
	private const uint GenericWrite = 0x40000000;

	private const uint DigcfPresent = 0x00000002;
	private const uint DigcfDeviceInterface = 0x00000010;

	private const int HidpStatusSuccess = 0x00110000;

	// The device path lives immediately after the leading cbSize DWORD of SP_DEVICE_INTERFACE_DETAIL_DATA_W
	// on every architecture, so the buffer is read directly and the struct itself is never declared.
	private const int DeviceInterfaceDetailPathOffset = 4;

	[StructLayout( LayoutKind.Sequential )]
	private struct SP_DEVICE_INTERFACE_DATA
	{
		public uint cbSize;
		public Guid InterfaceClassGuid;
		public uint Flags;
		public nuint Reserved;
	}

	[LibraryImport( "setupapi.dll", EntryPoint = "SetupDiGetClassDevsW", StringMarshalling = StringMarshalling.Utf16 )]
	private static partial IntPtr SetupDiGetClassDevs( in Guid classGuid, string? enumerator, IntPtr hwndParent, uint flags );

	[LibraryImport( "setupapi.dll" )]
	[return: MarshalAs( UnmanagedType.Bool )]
	private static partial bool SetupDiEnumDeviceInterfaces( IntPtr deviceInfoSet, IntPtr deviceInfoData, in Guid interfaceClassGuid, uint memberIndex, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData );

	[LibraryImport( "setupapi.dll", EntryPoint = "SetupDiGetDeviceInterfaceDetailW" )]
	[return: MarshalAs( UnmanagedType.Bool )]
	private static unsafe partial bool SetupDiGetDeviceInterfaceDetail( IntPtr deviceInfoSet, in SP_DEVICE_INTERFACE_DATA deviceInterfaceData, byte* deviceInterfaceDetailData, uint deviceInterfaceDetailDataSize, uint* requiredSize, IntPtr deviceInfoData );

	[LibraryImport( "setupapi.dll" )]
	[return: MarshalAs( UnmanagedType.Bool )]
	private static partial bool SetupDiDestroyDeviceInfoList( IntPtr deviceInfoSet );

	// Enumerate every present HID collection belonging to the given vendor. Best effort throughout:
	// a collection that cannot be opened for query or does not answer HidP_GetCaps is skipped rather
	// than failing the whole scan, because unrelated vendor devices should never break wheel discovery.
	public static unsafe List<HidCollectionInfo> Enumerate( ushort vendorId )
	{
		var collections = new List<HidCollectionInfo>();

		PInvoke.HidD_GetHidGuid( out var hidInterfaceGuid );

		var deviceInfoSet = SetupDiGetClassDevs( hidInterfaceGuid, null, IntPtr.Zero, DigcfPresent | DigcfDeviceInterface );

		if ( deviceInfoSet == IntPtr.Zero || deviceInfoSet == new IntPtr( -1 ) )
		{
			return collections;
		}

		try
		{
			for ( var memberIndex = 0u; ; memberIndex++ )
			{
				var deviceInterfaceData = new SP_DEVICE_INTERFACE_DATA { cbSize = (uint) Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>() };

				if ( !SetupDiEnumDeviceInterfaces( deviceInfoSet, IntPtr.Zero, hidInterfaceGuid, memberIndex, ref deviceInterfaceData ) )
				{
					break;
				}

				var devicePath = GetDeviceInterfacePath( deviceInfoSet, deviceInterfaceData );

				if ( devicePath == null )
				{
					continue;
				}

				var collectionInfo = TryDescribeCollection( devicePath, vendorId );

				if ( collectionInfo != null )
				{
					collections.Add( collectionInfo );
				}
			}
		}
		finally
		{
			SetupDiDestroyDeviceInfoList( deviceInfoSet );
		}

		return collections;
	}

	// SetupDiGetDeviceInterfaceDetail returns a variable-length structure, so it is called twice: once to
	// learn the byte count, once to fill a buffer of that size. cbSize describes the fixed header only and
	// is the packed header size (6 on 32-bit, 8 on 64-bit), NOT the size of the buffer being passed in.
	private static unsafe string? GetDeviceInterfacePath( IntPtr deviceInfoSet, SP_DEVICE_INTERFACE_DATA deviceInterfaceData )
	{
		var requiredSize = 0u;

		SetupDiGetDeviceInterfaceDetail( deviceInfoSet, deviceInterfaceData, null, 0, &requiredSize, IntPtr.Zero );

		if ( requiredSize <= DeviceInterfaceDetailPathOffset )
		{
			return null;
		}

		var buffer = new byte[ requiredSize ];

		fixed ( byte* bufferPointer = buffer )
		{
			*(uint*) bufferPointer = (uint) ( ( IntPtr.Size == 8 ) ? 8 : 6 );

			if ( !SetupDiGetDeviceInterfaceDetail( deviceInfoSet, deviceInterfaceData, bufferPointer, requiredSize, null, IntPtr.Zero ) )
			{
				return null;
			}

			return Marshal.PtrToStringUni( (IntPtr) ( bufferPointer + DeviceInterfaceDetailPathOffset ) );
		}
	}

	// Open with zero desired access - a query-only handle reads attributes and capabilities without
	// contending with whatever already owns the device for I/O (the game, the driver, G HUB).
	private static unsafe HidCollectionInfo? TryDescribeCollection( string devicePath, ushort vendorId )
	{
		using var deviceHandle = PInvoke.CreateFile( devicePath, 0, FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE, null, FILE_CREATION_DISPOSITION.OPEN_EXISTING, 0, null );

		if ( deviceHandle.IsInvalid )
		{
			return null;
		}

		if ( !PInvoke.HidD_GetAttributes( deviceHandle, out var attributes ) )
		{
			return null;
		}

		if ( attributes.VendorID != vendorId )
		{
			return null;
		}

		if ( !PInvoke.HidD_GetPreparsedData( deviceHandle, out var preparsedData ) )
		{
			return null;
		}

		try
		{
			if ( PInvoke.HidP_GetCaps( preparsedData, out var capabilities ) != HidpStatusSuccess )
			{
				return null;
			}

			return new HidCollectionInfo
			{
				DevicePath = devicePath,
				VendorId = attributes.VendorID,
				ProductId = attributes.ProductID,
				UsagePage = capabilities.UsagePage,
				Usage = capabilities.Usage,
				InputReportByteLength = capabilities.InputReportByteLength,
				OutputReportByteLength = capabilities.OutputReportByteLength
			};
		}
		finally
		{
			PInvoke.HidD_FreePreparsedData( preparsedData );
		}
	}

	// Open a collection for report I/O. Overlapped so reads can be abandoned on a timeout - a HID++
	// request whose reply never arrives must not wedge the caller's thread forever.
	public static FileStream? Open( string devicePath )
	{
		SafeFileHandle deviceHandle;

		try
		{
			deviceHandle = PInvoke.CreateFile( devicePath, GenericRead | GenericWrite, FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE, null, FILE_CREATION_DISPOSITION.OPEN_EXISTING, FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_OVERLAPPED, null );
		}
		catch ( Exception )
		{
			return null;
		}

		if ( deviceHandle.IsInvalid )
		{
			deviceHandle.Dispose();

			return null;
		}

		try
		{
			return new FileStream( deviceHandle, FileAccess.ReadWrite, 0, true );
		}
		catch ( Exception )
		{
			deviceHandle.Dispose();

			return null;
		}
	}

	// Read one input report, giving up after timeoutMilliseconds. Returns the byte count, or 0 when the
	// read timed out or failed. The cancellation both unblocks us and cancels the pending overlapped read
	// at the driver, so a late reply cannot land in a later caller's buffer.
	public static int ReadWithTimeout( FileStream stream, byte[] buffer, int timeoutMilliseconds )
	{
		using var cancellationTokenSource = new CancellationTokenSource( timeoutMilliseconds );

		try
		{
			return stream.ReadAsync( buffer.AsMemory(), cancellationTokenSource.Token ).AsTask().GetAwaiter().GetResult();
		}
		catch ( Exception )
		{
			return 0;
		}
	}
}
