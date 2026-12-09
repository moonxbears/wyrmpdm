using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace HackPDM.Tests.Core;

/// <summary>
/// Builds minimal, spec-compliant MS-CFB (OLE2) SolidWorks test containers (&lt;16 KB each)
/// so unit, staging, and workflow tests never require the 110 MiB <c>support_files/</c> binaries.
/// </summary>
internal sealed class SyntheticOleBuilder
{
	private static readonly byte[] OleSignature = [ 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 ];
	private static readonly Guid UserDefinedFmtId = new( "D5CDD505-2E9C-101B-9397-08002B2CF9AE" );
	private const uint FreeSect = 0xFFFFFFFF;
	private const uint EndOfChain = 0xFFFFFFFE;
	private const uint FatSect = 0xFFFFFFFD;
	private const uint NoStream = 0xFFFFFFFF;
	private const int SectorSize = 512;
	private const int MiniSectorSize = 64;
	private const int MiniCutoff = 4096;

	private sealed class Node( string name, bool isStorage )
	{
		public string Name { get; } = name;
		public bool IsStorage { get; } = isStorage;
		public byte[]? Data { get; set; }
		public List<Node> Children { get; } = [];
		public int DirIndex { get; set; } = -1;
		public uint Left { get; set; } = NoStream;
		public uint Right { get; set; } = NoStream;
		public uint Child { get; set; } = NoStream;
		public uint Start { get; set; } = EndOfChain;
		public uint Size { get; set; }
	}

	private readonly Node _root = new( "Root Entry", isStorage: true );

	public SyntheticOleBuilder AddStream( string path, byte[] data )
	{
		string[] parts = path.Split( '/', StringSplitOptions.RemoveEmptyEntries );
		if( parts.Length == 0 )
			throw new ArgumentException( "Stream path cannot be empty.", nameof( path ) );

		Node current = _root;
		for( int i = 0; i < parts.Length - 1; i++ )
		{
			Node? next = current.Children.FirstOrDefault( c => c.Name == parts[ i ] );
			if( next is null )
			{
				next = new Node( parts[ i ], isStorage: true );
				current.Children.Add( next );
			}
			current = next;
		}
		Node leaf = new( parts[ ^1 ], isStorage: false ) { Data = data };
		current.Children.RemoveAll( c => c.Name == leaf.Name );
		current.Children.Add( leaf );
		return this;
	}

	public SyntheticOleBuilder AddZlbStream( string path, byte[] uncompressed )
		=> AddStream( path + "__ZLB", BuildZlbPayload( uncompressed ) );

	public static byte[] BuildZlbPayload( byte[] uncompressed )
	{
		using MemoryStream compressed = new();
		using( ZLibStream z = new( compressed, CompressionLevel.Optimal, leaveOpen: true ) )
			z.Write( uncompressed );
		byte[] zlibBytes = compressed.ToArray();
		byte[] payload = new byte[ 24 + zlibBytes.Length ];
		BinaryPrimitives.WriteUInt32LittleEndian( payload.AsSpan( 16 ), (uint)uncompressed.Length );
		BinaryPrimitives.WriteUInt32LittleEndian( payload.AsSpan( 20 ), (uint)zlibBytes.Length );
		zlibBytes.CopyTo( payload, 24 );
		return payload;
	}

	public byte[] Build()
	{
		List<Node> flat = [ _root ];
		AssignTree( _root, flat );

		List<byte> miniStream = [];
		List<uint> miniFat = [];
		List<Node> largeStreams = [];

		foreach( Node node in flat )
		{
			if( node == _root || node.IsStorage )
				continue;
			byte[] data = node.Data ?? [];
			node.Size = (uint)data.Length;
			if( data.Length == 0 )
			{
				node.Start = EndOfChain;
			}
			else if( data.Length < MiniCutoff )
			{
				node.Start = AllocateChain( data, MiniSectorSize, miniStream, miniFat );
			}
			else
			{
				largeStreams.Add( node );
			}
		}

		int dataSectorCount =
			( miniStream.Count > 0 ? ( miniStream.Count + SectorSize - 1 ) / SectorSize : 0 )
			+ ( miniFat.Count > 0 ? ( miniFat.Count * 4 + SectorSize - 1 ) / SectorSize : 0 )
			+ largeStreams.Sum( static s => Math.Max( 1, ( s.Data!.Length + SectorSize - 1 ) / SectorSize ) )
			+ ( ( flat.Count + 3 ) / 4 );
		int fatSectorCount = Math.Max( 1, ( dataSectorCount + 126 ) / 127 );
		if( fatSectorCount > 109 )
			throw new InvalidOperationException( "SyntheticOleBuilder exceeded 109 header FAT sectors." );

		List<uint> fat = new( fatSectorCount + dataSectorCount );
		List<byte[]> allSectors = new( fatSectorCount + dataSectorCount );
		for( int f = 0; f < fatSectorCount; f++ )
		{
			fat.Add( FatSect );
			allSectors.Add( new byte[ SectorSize ] );
		}

		uint AllocateRegular( byte[] bytes )
		{
			int count = Math.Max( 1, ( bytes.Length + SectorSize - 1 ) / SectorSize );
			uint first = (uint)allSectors.Count;
			for( int i = 0; i < count; i++ )
			{
				byte[] sec = new byte[ SectorSize ];
				int offset = i * SectorSize;
				int take = Math.Min( SectorSize, bytes.Length - offset );
				if( take > 0 )
					bytes.AsSpan( offset, take ).CopyTo( sec );
				allSectors.Add( sec );
				fat.Add( i == count - 1 ? EndOfChain : (uint)( first + i + 1 ) );
			}
			return first;
		}

		if( miniStream.Count > 0 )
		{
			_root.Size = (uint)miniStream.Count;
			_root.Start = AllocateRegular( [ .. miniStream ] );
		}

		uint miniFatStart = EndOfChain;
		uint miniFatSectorCount = 0;
		if( miniFat.Count > 0 )
		{
			byte[] miniFatBytes = new byte[ miniFat.Count * 4 ];
			for( int i = 0; i < miniFat.Count; i++ )
				BinaryPrimitives.WriteUInt32LittleEndian( miniFatBytes.AsSpan( i * 4 ), miniFat[ i ] );
			miniFatStart = AllocateRegular( miniFatBytes );
			miniFatSectorCount = (uint)(( miniFatBytes.Length + SectorSize - 1 ) / SectorSize);
		}

		foreach( Node large in largeStreams )
			large.Start = AllocateRegular( large.Data! );

		byte[] dirBytes = new byte[ (( flat.Count + 3 ) / 4) * SectorSize ];
		for( int i = 0; i < flat.Count; i++ )
			WriteDirEntry( dirBytes.AsSpan( i * 128, 128 ), flat[ i ] );
		uint dirStart = AllocateRegular( dirBytes );

		for( int f = 0; f < fatSectorCount; f++ )
		{
			byte[] fatSector = allSectors[ f ];
			for( int i = 0; i < 128; i++ )
			{
				int idx = f * 128 + i;
				BinaryPrimitives.WriteUInt32LittleEndian( fatSector.AsSpan( i * 4 ), idx < fat.Count ? fat[ idx ] : FreeSect );
			}
		}

		byte[] output = new byte[ SectorSize + allSectors.Count * SectorSize ];
		WriteHeader( output.AsSpan( 0, SectorSize ), (uint)fatSectorCount, dirStart, miniFatStart, miniFatSectorCount );
		for( int i = 0; i < allSectors.Count; i++ )
			allSectors[ i ].CopyTo( output, SectorSize + i * SectorSize );
		return output;
	}

	private static uint AllocateChain( byte[] data, int unitSize, List<byte> backing, List<uint> chain )
	{
		uint first = (uint)( backing.Count / unitSize );
		int count = ( data.Length + unitSize - 1 ) / unitSize;
		for( int i = 0; i < count; i++ )
		{
			int offset = i * unitSize;
			int take = Math.Min( unitSize, data.Length - offset );
			for( int b = 0; b < take; b++ )
				backing.Add( data[ offset + b ] );
			for( int b = take; b < unitSize; b++ )
				backing.Add( 0 );
			chain.Add( i == count - 1 ? EndOfChain : (uint)( first + i + 1 ) );
		}
		return first;
	}

	private static void AssignTree( Node parent, List<Node> flat )
	{
		if( parent.Children.Count == 0 )
			return;
		List<Node> sorted = [ .. parent.Children.OrderBy( c => c.Name, StringComparer.Ordinal ) ];
		foreach( Node child in sorted )
		{
			child.DirIndex = flat.Count;
			flat.Add( child );
		}
		parent.Child = BuildBalancedBst( sorted, 0, sorted.Count - 1 );
		foreach( Node child in sorted )
		{
			if( child.IsStorage )
				AssignTree( child, flat );
		}
	}

	private static uint BuildBalancedBst( List<Node> nodes, int lo, int hi )
	{
		if( lo > hi )
			return NoStream;
		int mid = lo + ( hi - lo ) / 2;
		Node n = nodes[ mid ];
		n.Left = BuildBalancedBst( nodes, lo, mid - 1 );
		n.Right = BuildBalancedBst( nodes, mid + 1, hi );
		return (uint)n.DirIndex;
	}

	private static void WriteHeader(
		Span<byte> h, uint fatSectors, uint dirStart, uint miniFatStart, uint miniFatSectors )
	{
		OleSignature.CopyTo( h );
		BinaryPrimitives.WriteUInt16LittleEndian( h[ 0x18.. ], 0x003E );
		BinaryPrimitives.WriteUInt16LittleEndian( h[ 0x1A.. ], 0x0003 );
		BinaryPrimitives.WriteUInt16LittleEndian( h[ 0x1C.. ], 0xFFFE );
		BinaryPrimitives.WriteUInt16LittleEndian( h[ 0x1E.. ], 9 );
		BinaryPrimitives.WriteUInt16LittleEndian( h[ 0x20.. ], 6 );
		BinaryPrimitives.WriteUInt32LittleEndian( h[ 0x2C.. ], fatSectors );
		BinaryPrimitives.WriteUInt32LittleEndian( h[ 0x30.. ], dirStart );
		BinaryPrimitives.WriteUInt32LittleEndian( h[ 0x38.. ], MiniCutoff );
		BinaryPrimitives.WriteUInt32LittleEndian( h[ 0x3C.. ], miniFatStart );
		BinaryPrimitives.WriteUInt32LittleEndian( h[ 0x40.. ], miniFatSectors );
		BinaryPrimitives.WriteUInt32LittleEndian( h[ 0x44.. ], EndOfChain );
		BinaryPrimitives.WriteUInt32LittleEndian( h[ 0x48.. ], 0 );
		for( int i = 0; i < 109; i++ )
			BinaryPrimitives.WriteUInt32LittleEndian( h[ ( 0x4C + i * 4 ).. ], i < fatSectors ? (uint)i : FreeSect );
	}

	private static void WriteDirEntry( Span<byte> entry, Node node )
	{
		byte[] utf16 = Encoding.Unicode.GetBytes( node.Name + "\0" );
		utf16.CopyTo( entry );
		BinaryPrimitives.WriteUInt16LittleEndian( entry[ 0x40.. ], (ushort)utf16.Length );
		entry[ 0x42 ] = node == null ? (byte)0 : node.Name == "Root Entry" ? (byte)5 : node.IsStorage ? (byte)1 : (byte)2;
		entry[ 0x43 ] = 1; // black node
		BinaryPrimitives.WriteUInt32LittleEndian( entry[ 0x44.. ], node!.Left );
		BinaryPrimitives.WriteUInt32LittleEndian( entry[ 0x48.. ], node.Right );
		BinaryPrimitives.WriteUInt32LittleEndian( entry[ 0x4C.. ], node.Child );
		BinaryPrimitives.WriteUInt32LittleEndian( entry[ 0x74.. ], node.Start );
		BinaryPrimitives.WriteUInt32LittleEndian( entry[ 0x78.. ], node.Size );
	}

	/// <summary>Builds a valid MS-OLEPS user-defined property set stream (<c>\u0005DocumentSummaryInformation</c> / <c>Config-N-Properties</c>).</summary>
	public static byte[] BuildOlePropertySet(
		IEnumerable<(string Name, ushort VarType, object Value)> properties,
		int codePage = 1252 )
	{
		var propList = properties.ToList();
		Encoding enc = codePage switch
		{
			65001 => Encoding.UTF8,
			1200 => Encoding.Unicode,
			_ => Encoding.Latin1,
		};

		// Build dictionary payload (pid=0)
		using MemoryStream dict = new();
		WriteU32( dict, (uint)propList.Count );
		for( int i = 0; i < propList.Count; i++ )
		{
			uint pid = (uint)( i + 2 );
			byte[] nameBytes = enc.GetBytes( propList[ i ].Name + "\0" );
			WriteU32( dict, pid );
			WriteU32( dict, codePage == 1200 ? (uint)( nameBytes.Length / 2 ) : (uint)nameBytes.Length );
			dict.Write( nameBytes );
			if( codePage == 1200 )
			{
				while( ( dict.Length & 3 ) != 0 )
					dict.WriteByte( 0 );
			}
		}

		// Build each property value blob (type + payload)
		List<(uint Pid, byte[] Blob)> entries =
		[
			( 0u, dict.ToArray() ),
			( 1u, BuildScalarBlob( OlePropertySet.VarType.I2, (short)codePage, codePage, enc ) ),
		];
		for( int i = 0; i < propList.Count; i++ )
		{
			(string _, ushort vt, object val) = propList[ i ];
			entries.Add( ( (uint)( i + 2 ), BuildScalarBlob( vt, val, codePage, enc ) ) );
		}

		// Assemble section
		int dirTableBytes = entries.Count * 8;
		int bodyOffset = 8 + dirTableBytes;
		using MemoryStream section = new();
		section.SetLength( bodyOffset );
		section.Position = bodyOffset;

		List<(uint Pid, uint RelOffset)> offsets = [];
		foreach( (uint pid, byte[] blob) in entries )
		{
			offsets.Add( ( pid, (uint)section.Position ) );
			section.Write( blob );
			while( ( section.Position & 3 ) != 0 )
				section.WriteByte( 0 );
		}

		section.Position = 0;
		WriteU32( section, (uint)section.Length );
		WriteU32( section, (uint)entries.Count );
		foreach( (uint pid, uint relOffset) in offsets )
		{
			WriteU32( section, pid );
			WriteU32( section, relOffset );
		}

		byte[] sectionBytes = section.ToArray();
		byte[] stream = new byte[ 48 + sectionBytes.Length ];
		BinaryPrimitives.WriteUInt16LittleEndian( stream.AsSpan( 0 ), 0xFFFE );
		BinaryPrimitives.WriteUInt32LittleEndian( stream.AsSpan( 24 ), 1 );
		UserDefinedFmtId.TryWriteBytes( stream.AsSpan( 28, 16 ) );
		BinaryPrimitives.WriteUInt32LittleEndian( stream.AsSpan( 44 ), 48 );
		sectionBytes.CopyTo( stream, 48 );
		return stream;
	}

	/// <summary>Builds a valid <c>Contents/CMgrHdr2</c> MFC archive for document version 13000.</summary>
	public static byte[] BuildConfigHeader2( params (int Id, string Name)[] configs )
	{
		using MemoryStream ms = new();
		// dmConfigMgrHeader_c object tag: 0xFFFF + schema 1 + class name
		WriteU16( ms, 0xFFFF );
		WriteU16( ms, 1 );
		byte[] mgrName = Encoding.ASCII.GetBytes( "dmConfigMgrHeader_c" );
		WriteU16( ms, (ushort)mgrName.Length );
		ms.Write( mgrName );
		WriteU16( ms, (ushort)configs.Length );

		for( int i = 0; i < configs.Length; i++ )
		{
			WriteU16( ms, 0x8001 ); // back-ref tag (bit 0x8000 set)
			WriteU32( ms, 0 );      // header flags
			WriteMfcCString( ms, configs[ i ].Name );
			WriteU32( ms, (uint)configs[ i ].Id );
			WriteU32( ms, 0 );      // VerField4
			WriteMfcCString( ms, "" ); // VerParent name
			WriteU32( ms, 0 );      // VerParent flags
			WriteU32( ms, 0 );      // VerField7
			WriteMfcCString( ms, "" ); // VerAltName 1
			WriteMfcCString( ms, "" ); // VerAltName 2
			WriteU32( ms, 0 );      // VerField10
			WriteU32( ms, 0 );      // VerField11
			WriteU32( ms, 0 );      // VerField12
			WriteU32( ms, 0 );      // VerField13
		}
		return ms.ToArray();
	}

	/// <summary>Builds an OLE <c>Header2</c> payload holding UTF-16LE external reference paths.</summary>
	public static byte[] BuildOleHeader2Refs( params string[] paths )
	{
		using MemoryStream ms = new();
		WriteU32( ms, 1 );
		foreach( string path in paths )
			ms.Write( Encoding.Unicode.GetBytes( path + "\0" ) );
		return ms.ToArray();
	}

	private static byte[] BuildScalarBlob( ushort vt, object value, int codePage, Encoding enc )
	{
		using MemoryStream ms = new();
		WriteU16( ms, vt );
		WriteU16( ms, 0 );
		switch( vt )
		{
			case OlePropertySet.VarType.I1:
				ms.WriteByte( unchecked((byte)Convert.ToSByte( value )) );
				break;
			case OlePropertySet.VarType.UI1:
				ms.WriteByte( Convert.ToByte( value ) );
				break;
			case OlePropertySet.VarType.I2:
				WriteU16( ms, unchecked((ushort)Convert.ToInt16( value )) );
				break;
			case OlePropertySet.VarType.UI2:
				WriteU16( ms, Convert.ToUInt16( value ) );
				break;
			case OlePropertySet.VarType.I4:
			case OlePropertySet.VarType.Int:
				WriteU32( ms, unchecked((uint)Convert.ToInt32( value )) );
				break;
			case OlePropertySet.VarType.UI4:
			case OlePropertySet.VarType.UInt:
				WriteU32( ms, Convert.ToUInt32( value ) );
				break;
			case OlePropertySet.VarType.I8:
				WriteU64( ms, unchecked((ulong)Convert.ToInt64( value )) );
				break;
			case OlePropertySet.VarType.UI8:
				WriteU64( ms, Convert.ToUInt64( value ) );
				break;
			case OlePropertySet.VarType.R4:
			{
				Span<byte> b = stackalloc byte[ 4 ];
				BinaryPrimitives.WriteSingleLittleEndian( b, Convert.ToSingle( value ) );
				ms.Write( b );
				break;
			}
			case OlePropertySet.VarType.R8:
			{
				Span<byte> b = stackalloc byte[ 8 ];
				BinaryPrimitives.WriteDoubleLittleEndian( b, Convert.ToDouble( value ) );
				ms.Write( b );
				break;
			}
			case OlePropertySet.VarType.Cy:
				WriteU64( ms, unchecked((ulong)decimal.ToInt64( decimal.Round( Convert.ToDecimal( value ) * 10_000m ) )) );
				break;
			case OlePropertySet.VarType.Bool:
				WriteU16( ms, Convert.ToBoolean( value ) ? (ushort)0xFFFF : (ushort)0x0000 );
				break;
			case OlePropertySet.VarType.Date:
			{
				Span<byte> b = stackalloc byte[ 8 ];
				BinaryPrimitives.WriteDoubleLittleEndian( b, ( (DateTime)value ).ToOADate() );
				ms.Write( b );
				break;
			}
			case OlePropertySet.VarType.FileTime:
				WriteU64( ms, unchecked((ulong)( (DateTime)value ).ToFileTimeUtc()) );
				break;
			case OlePropertySet.VarType.LpWStr:
			{
				string text = (string)value + "\0";
				WriteU32( ms, (uint)text.Length );
				ms.Write( Encoding.Unicode.GetBytes( text ) );
				break;
			}
			case OlePropertySet.VarType.LpStr:
			case OlePropertySet.VarType.BStr:
			{
				string text = (string)value + "\0";
				byte[] bytes = enc.GetBytes( text );
				WriteU32( ms, codePage == 1200 ? (uint)( bytes.Length / 2 ) : (uint)bytes.Length );
				ms.Write( bytes );
				break;
			}
			default:
				throw new NotSupportedException( $"Unsupported synthetic VarType {vt}" );
		}
		return ms.ToArray();
	}

	private static void WriteMfcCString( Stream s, string text )
	{
		bool ascii = text.All( static c => c < 0x80 );
		if( ascii && text.Length < 0xFF )
		{
			s.WriteByte( (byte)text.Length );
			s.Write( Encoding.Latin1.GetBytes( text ) );
			return;
		}
		s.WriteByte( 0xFF );
		WriteU16( s, 0xFFFE );
		if( text.Length < 0xFF )
		{
			s.WriteByte( (byte)text.Length );
		}
		else
		{
			s.WriteByte( 0xFF );
			WriteU16( s, (ushort)text.Length );
		}
		s.Write( Encoding.Unicode.GetBytes( text ) );
	}

	private static void WriteU16( Stream s, ushort v )
	{
		Span<byte> b = stackalloc byte[ 2 ];
		BinaryPrimitives.WriteUInt16LittleEndian( b, v );
		s.Write( b );
	}

	private static void WriteU32( Stream s, uint v )
	{
		Span<byte> b = stackalloc byte[ 4 ];
		BinaryPrimitives.WriteUInt32LittleEndian( b, v );
		s.Write( b );
	}

	private static void WriteU64( Stream s, ulong v )
	{
		Span<byte> b = stackalloc byte[ 8 ];
		BinaryPrimitives.WriteUInt64LittleEndian( b, v );
		s.Write( b );
	}
}
