using System.ComponentModel;
using System.Globalization;

namespace HackPDM.Core.Odoo.Models;

/// <summary>DTOs returned by hp.directory custom RPC methods.</summary>
[Bindable( true )]
public sealed record RemoteEntryDto(
	string Name, int Id, string? Type, int? CheckoutUserId, string? Category, string? FullName,
	long Size, int? LatestVersionId, int? LatestReleaseId, string? LatestChecksum, DateTime? LatestDate, bool Deleted )
{
	internal static RemoteEntryDto FromRow( string name, IReadOnlyDictionary<string, object?> row ) => new(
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
		Deleted: row.GetValueOrDefault( "deleted" ) is true );

	internal static IReadOnlyList<RemoteEntryDto> ListFrom( IReadOnlyDictionary<string, object?>? map )
		=> map is not { Count: > 0 }
			? []
			: [ .. map.Where( static kv => kv.Value is IReadOnlyDictionary<string, object?> )
				.Select( static kv => FromRow( kv.Key, (IReadOnlyDictionary<string, object?>)kv.Value! ) ) ];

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
	IReadOnlyList<RemoteEntryDto> Entries )
{
	internal static SubdirectoryDto FromRow( IReadOnlyDictionary<string, object?> row )
		=> new(
			Id: row.GetValueOrDefault( "id" ) switch { int i => i, long l => (int)l, _ => 0 },
			Name: row.GetValueOrDefault( "name" ) as string ?? "",
			Directories: row.GetValueOrDefault( "directories" ) is IReadOnlyDictionary<string, object?> { Count: > 0 } dirsObj
				? [ .. dirsObj.Values.OfType<IReadOnlyDictionary<string, object?>>().Select( FromRow ) ]
				: [],
			Entries: RemoteEntryDto.ListFrom( row.GetValueOrDefault( "entries" ) as IReadOnlyDictionary<string, object?> ) );
}

public readonly record struct LastAvailableDirectory( int Index, int DirectoryId );
