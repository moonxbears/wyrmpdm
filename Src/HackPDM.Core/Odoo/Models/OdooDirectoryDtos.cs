using System.Collections;
using System.ComponentModel;
using System.Globalization;

namespace HackPDM.Core.Odoo.Models;

/// <summary>DTOs returned by hp.directory custom RPC methods.</summary>
[Bindable( true )]
public sealed record RemoteEntryDto(
	string Name, int Id, string? Type, int? CheckoutUserId, string? Category, string? FullName,
	long Size, int? LatestVersionId, int? LatestReleaseId, string? LatestChecksum, DateTime? LatestDate, bool Deleted,
	int? CheckoutNodeId = null, string? CheckoutNodeName = null )
{
	internal static RemoteEntryDto FromRow( string name, IReadOnlyDictionary<string, object?> row )
	{
		object? rawNode = row.GetValueOrDefault( "checkout_node" );
		int? nodeId = ReadMany2OneId( rawNode ) ?? ReadInt( row.GetValueOrDefault( "checkout_node_id" ) );
		if( nodeId is 0 )
			nodeId = null;
		string? nodeName = ReadMany2OneName( rawNode ) ?? ( row.GetValueOrDefault( "checkout_node_name" ) as string );
		if( string.IsNullOrWhiteSpace( nodeName ) )
			nodeName = null;

		return new(
			Name: name,
			Id: ReadInt( row.GetValueOrDefault( "id" ) ) ?? 0,
			Type: row.GetValueOrDefault( "type" ) as string,
			CheckoutUserId: ReadInt( row.GetValueOrDefault( "checkout" ) ) is int user and not 0 ? user : null,
			Category: row.GetValueOrDefault( "category" ) as string,
			FullName: row.GetValueOrDefault( "fullname" ) as string,
			Size: ReadLong( row.GetValueOrDefault( "size" ) ),
			LatestVersionId: ReadInt( row.GetValueOrDefault( "latest" ) ),
			LatestReleaseId: ReadInt( row.GetValueOrDefault( "release" ) ),
			LatestChecksum: row.GetValueOrDefault( "latest_checksum" ) as string,
			LatestDate: DateTime.TryParse( row.GetValueOrDefault( "latest_date" ) as string, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime date ) ? date : null,
			Deleted: row.GetValueOrDefault( "deleted" ) is true,
			CheckoutNodeId: nodeId,
			CheckoutNodeName: nodeName );
	}

	internal static IReadOnlyList<RemoteEntryDto> ListFrom( IReadOnlyDictionary<string, object?>? map )
		=> map is not { Count: > 0 }
			? []
			: [ .. map.Where( static kv => kv.Value is IReadOnlyDictionary<string, object?> )
				.Select( static kv => FromRow( kv.Key, (IReadOnlyDictionary<string, object?>)kv.Value! ) ) ];

	private static int? ReadMany2OneId( object? value )
		=> value switch
		{
			IList { Count: > 0 } pair => ReadInt( pair[ 0 ] ),
			_ => ReadInt( value ),
		};

	private static string? ReadMany2OneName( object? value )
		=> value is IList { Count: > 1 } pair ? pair[ 1 ] as string : null;

	private static int? ReadInt( object? value )
		=> value switch
		{
			int i => i,
			long l when l is >= int.MinValue and <= int.MaxValue => (int)l,
			_ => null,
		};

	private static long ReadLong( object? value )
		=> value switch
		{
			long l => l,
			int i => i,
			double d => (long)d,
			_ => 0,
		};
}

[Bindable( true )]
public sealed record SubdirectoryDto(
	int Id,
	string Name,
	IReadOnlyList<SubdirectoryDto> Directories,
	IReadOnlyList<RemoteEntryDto> Entries,
	bool IsDeleted = false )
{
	internal static SubdirectoryDto FromRow( IReadOnlyDictionary<string, object?> row )
		=> new(
			Id: row.GetValueOrDefault( "id" ) switch { int i => i, long l => (int)l, _ => 0 },
			Name: row.GetValueOrDefault( "name" ) as string ?? "",
			Directories: row.GetValueOrDefault( "directories" ) is IReadOnlyDictionary<string, object?> { Count: > 0 } dirsObj
				? [ .. dirsObj.Values.OfType<IReadOnlyDictionary<string, object?>>().Select( FromRow ) ]
				: [],
			Entries: RemoteEntryDto.ListFrom( row.GetValueOrDefault( "entries" ) as IReadOnlyDictionary<string, object?> ),
			IsDeleted: row.GetValueOrDefault( "deleted" ) is true );
}

public readonly record struct LastAvailableDirectory( int Index, int DirectoryId );
