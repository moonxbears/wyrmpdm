using HackPDM.Core.Odoo;
using HackPDM.Core.Primitives;

namespace HackPDM.Core.Pdm;

/// <summary>Pure status resolution comparing remote Odoo metadata against local disk state.</summary>
public static class EntryStatusResolver
{

	public static FileStatus ResolveRemote(
		bool? deleted, int? checkoutUserId, int myUserId, object? latestChecksum,
		string? localChecksum, DateTime? remoteDate, DateTime? localModified )
	{
		if( deleted is not false )
			return FileStatus.Dt;
		if( checkoutUserId is not ( null or 0 ) )
			return checkoutUserId == myUserId ? FileStatus.Cm : FileStatus.Co;

		return latestChecksum switch
		{
			bool => FileStatus.NoVersions,
			string when localChecksum is null => localModified is null ? FileStatus.Ro : FileStatus.Unknown,
			string latest when string.Equals( localChecksum, latest, StringComparison.OrdinalIgnoreCase ) => FileStatus.Ok,
			string => remoteDate > localModified ? FileStatus.Nv : FileStatus.Lm,
			_ => FileStatus.Unknown,
		};
	}

	public static FileStatus ResolveLocal( bool restrictTypes, bool filtered, bool knownType, bool ignored )
		=> restrictTypes && ignored
			? FileStatus.If
			: ( restrictTypes || filtered ) && !knownType ? FileStatus.Ft : FileStatus.Lo;

	public static bool IsFilteredName( string? name )
		=> OdooDefaults.Instance?.Lookups.EntryFilterRegex is { } regex && regex.IsMatch( name ?? "" );
}

public enum EntryOpenTarget
{
	None,
	Local,
	Remote,
}

/// <summary>Decides whether an entry opens locally, remotely, or cannot be opened.</summary>
public static class FileStatusPolicy
{
	private static bool HasLocalCopy( FileStatus status )
		=> status is FileStatus.Lm or FileStatus.Ok or FileStatus.Co or FileStatus.Ft or FileStatus.If or FileStatus.Cm;

	public static EntryOpenTarget ForOpen( bool hasRemoteId, FileStatus status )
		=> !hasRemoteId ? EntryOpenTarget.Local
			: status is FileStatus.Ro or FileStatus.Nv ? EntryOpenTarget.Remote
			: HasLocalCopy( status ) ? EntryOpenTarget.Local : EntryOpenTarget.None;

	public static EntryOpenTarget ForLatestRemote( bool hasRemoteId, FileStatus status )
		=> hasRemoteId && ( status is FileStatus.Ro or FileStatus.Nv || HasLocalCopy( status ) )
			? EntryOpenTarget.Remote
			: EntryOpenTarget.None;

	public static EntryOpenTarget ForLatestLocal( bool hasRemoteId, FileStatus status )
		=> !hasRemoteId || status is FileStatus.Nv || HasLocalCopy( status )
			? EntryOpenTarget.Local
			: EntryOpenTarget.None;
}
