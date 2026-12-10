using System.Text.RegularExpressions;

using HackPDM.Core.Odoo;
using HackPDM.Core.Primitives;

namespace HackPDM.Core.Pdm;

/// <summary>Pure status resolution comparing remote Odoo metadata against local disk state.</summary>
public static class EntryStatusResolver
{
	public static FileStatus ResolveRemote(
		bool? deleted, int? checkoutUserId, int myUserId, object? latestChecksum,
		string? localChecksum, DateTime? remoteDate, DateTime? localModified )
		=> ResolveRemote(
			deleted, checkoutUserId, myUserId, latestChecksum, localChecksum, remoteDate, localModified,
			checkoutNodeId: null, myNodeId: null );

	public static FileStatus ResolveRemote(
		bool? deleted, int? checkoutUserId, int myUserId, object? latestChecksum,
		string? localChecksum, DateTime? remoteDate, DateTime? localModified,
		int? checkoutNodeId, int? myNodeId )
	{
		if( deleted is not false )
			return FileStatus.Dt;
		if( checkoutUserId is not ( null or 0 ) )
		{
			if( checkoutUserId != myUserId || IsCheckedOutByMeOnOtherNode( checkoutUserId, myUserId, checkoutNodeId, myNodeId ) )
				return FileStatus.Co;
			return FileStatus.Cm;
		}

		return latestChecksum switch
		{
			bool => FileStatus.NoVersions,
			string when localChecksum is null => localModified is null ? FileStatus.Ro : FileStatus.Unknown,
			string latest when string.Equals( localChecksum, latest, StringComparison.OrdinalIgnoreCase ) => FileStatus.Ok,
			string => remoteDate > localModified ? FileStatus.Nv : FileStatus.Lm,
			_ => FileStatus.Unknown,
		};
	}

	public static bool IsCheckedOutByMeOnOtherNode(
		int? checkoutUserId, int myUserId, int? checkoutNodeId, int? myNodeId )
		=> myUserId > 0
			&& checkoutUserId == myUserId
			&& checkoutNodeId is > 0
			&& myNodeId is > 0
			&& checkoutNodeId != myNodeId;

	public static bool IsCheckedOutToCurrentWorkstation(
		int? checkoutUserId, int myUserId, int? checkoutNodeId, int? myNodeId )
		=> myUserId > 0
			&& checkoutUserId == myUserId
			&& !IsCheckedOutByMeOnOtherNode( checkoutUserId, myUserId, checkoutNodeId, myNodeId );

	public static string FormatCheckoutDisplay(
		string? checkoutUserName, int? checkoutUserId, int myUserId,
		int? checkoutNodeId, string? checkoutNodeName, int? myNodeId )
	{
		if( IsCheckedOutByMeOnOtherNode( checkoutUserId, myUserId, checkoutNodeId, myNodeId ) )
		{
			string nodeLabel = !string.IsNullOrWhiteSpace( checkoutNodeName )
				? checkoutNodeName.Trim()
				: checkoutNodeId is int nid and > 0 ? $"node #{nid}" : "another machine";
			return $"Checked out by you on {nodeLabel}";
		}
		return checkoutUserName ?? string.Empty;
	}

	public static FileStatus ResolveLocal( bool restrictTypes, bool filtered, bool knownType, bool ignored )
		=> ignored
			? FileStatus.If
			: ( restrictTypes || filtered ) && !knownType ? FileStatus.Ft : FileStatus.Lo;

	public static bool IsFilteredName( string? name )
	{
		if( OdooDefaults.Instance?.Lookups.EntryFilterRegex is not { } regex )
			return false;
		try
		{
			return regex.IsMatch( name ?? "" );
		}
		catch( RegexMatchTimeoutException )
		{
			return false;
		}
	}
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
