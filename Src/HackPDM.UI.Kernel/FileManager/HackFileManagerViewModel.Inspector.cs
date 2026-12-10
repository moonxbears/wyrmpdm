using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Pdm;
using HackPDM.Core.Primitives;
using HackPDM.Core.Services;
using HackPDM.Infrastructure;
using HackPDM.Presentation.Contracts;

namespace HackPDM.FileManager;

public sealed partial class HackFileManagerViewModel
{
	private CancellationTokenSource? _detailsCancellation;
	private CancellationTokenSource? _previewCancellation;
	private int _previewVersionGeneration;
	private EntryRow? _currentDetailEntry;
	private bool _isClearingDetails;
	private bool _isDetailsPaneVisible = true;
	private bool _isPreviewPaneVisible = true;
	private bool _previewLoadedForCurrent;

	internal bool IsClearingDetails => _isClearingDetails;

	public void SetInspectorVisibility( bool showDetails, bool showPreview )
	{
		bool detailsShown = !_isDetailsPaneVisible && showDetails;
		bool previewShown = !_isPreviewPaneVisible && showPreview;
		_isDetailsPaneVisible = showDetails;
		_isPreviewPaneVisible = showPreview;
		if( IsDisposed || _currentDetailEntry is not { } entry )
			return;
		if( detailsShown && !DetailStore.IsTabLoaded( SelectedDetailTab, entry ) )
			_ = LoadDetailsAsync( entry, "Loading details" );
		if( previewShown && !_previewLoadedForCurrent )
			_ = LoadEntryPreviewAsync( entry );
	}

	private void DisposeInspector()
	{
		CtsHelper.CancelAndDispose( ref _detailsCancellation );
		CtsHelper.CancelAndDispose( ref _previewCancellation );
	}

	public void ClearDetails()
	{
		_currentDetailEntry = null;
		_previewLoadedForCurrent = false;
		ClearDetailCollections();
	}

	private void ClearDetailCollections() => UiGuards.RunSuppressed( ref _isClearingDetails, () =>
	{
		SelectedHistory = null;
		DetailStore.Clear();
	} );

	public async Task ShowEntryDetailsAsync( EntryRow? entry )
	{
		if( IsDisposed || ( entry is null && _currentDetailEntry is null ) )
			return;
		_currentDetailEntry = entry;
		_previewLoadedForCurrent = false;
		ClearDetailCollections();
		await Task.WhenAll(
			LoadDetailsAsync( entry, "Loading details" ),
			LoadEntryPreviewAsync( entry ) );
	}

	public Task LoadSelectedDetailTabAsync( EntryRow? entry )
		=> LoadDetailsAsync( entry, "Switching detail tab" );

	public Task SetWhereUsedAllVersionsAsync( bool allVersions )
	{
		DetailStore.SetWhereUsedAllVersions( allVersions );
		if( IsDisposed
			|| _currentDetailEntry is not { } entry
			|| !string.Equals( SelectedDetailTab, PdmConstants.ParentTab, StringComparison.Ordinal ) )
			return Task.CompletedTask;
		return LoadDetailsAsync( entry, "Updating Where Used scope" );
	}

	public Task PreviewVersionAsync( int? versionId, string? localPath = null )
		=> LoadPreviewCoreAsync(
			versionId is > 0 || !string.IsNullOrEmpty( localPath ),
			async token =>
			{
				(byte[]? bytes, string? resolvedLocal) = await FetchPreviewBytesAsync(
					versionId,
					() => !string.IsNullOrEmpty( localPath ) && File.Exists( localPath ) ? localPath : null,
					preferLocal: false,
					token );
				return bytes is { Length: > 0 }
					? new EntryPreview( bytes, null )
					: !string.IsNullOrEmpty( resolvedLocal ) ? new EntryPreview( null, resolvedLocal ) : null;
			},
			$"version {versionId}" );

	private Task LoadEntryPreviewAsync( EntryRow? entry )
		=> LoadPreviewCoreAsync(
			entry is not null,
			async token =>
			{
				bool preferLocal = entry!.Status is FileStatus.Lo or FileStatus.Cm or FileStatus.Lm;
				(byte[]? image, string? localPath) = await FetchPreviewBytesAsync(
					entry.LatestId,
					() => entry.LocalFile is { Exists: true } local ? local.FullName : null,
					preferLocal,
					token );
				if( !token.IsCancellationRequested && ReferenceEquals( _currentDetailEntry, entry ) )
					_previewLoadedForCurrent = true;
				return image is { Length: > 0 }
					? new EntryPreview( image, null )
					: !string.IsNullOrEmpty( localPath ) ? new EntryPreview( null, localPath ) : null;
			},
			$"'{entry?.Name}'" );

	private async Task<(byte[]? Bytes, string? LocalPath)> FetchPreviewBytesAsync(
		int? versionId,
		Func<string?> resolveLocalPath,
		bool preferLocal,
		CancellationToken token )
	{
		if( token.IsCancellationRequested )
			return (null, null);

		if( preferLocal )
		{
			(byte[]? localBytes, string? localPath) = await TryFetchLocalPreviewAsync( resolveLocalPath, token );
			if( token.IsCancellationRequested )
				return (null, null);
			if( localBytes is { Length: > 0 } )
				return (localBytes, localPath);

			byte[]? fallbackRemote = versionId is > 0 ? await _details.GetPreviewImageAsync( versionId.Value, token ) : null;
			return token.IsCancellationRequested ? (null, null) : (fallbackRemote, localPath);
		}

		byte[]? bytes = versionId is > 0 ? await _details.GetPreviewImageAsync( versionId.Value, token ) : null;
		if( token.IsCancellationRequested )
			return (null, null);
		if( bytes is { Length: > 0 } )
			return (bytes, null);

		(byte[]? fallbackLocal, string? resolvedPath) = await TryFetchLocalPreviewAsync( resolveLocalPath, token );
		return token.IsCancellationRequested ? (null, null) : (fallbackLocal, resolvedPath);
	}

	private async Task<(byte[]? Bytes, string? LocalPath)> TryFetchLocalPreviewAsync(
		Func<string?> resolveLocalPath,
		CancellationToken token )
	{
		string? localPath = await Task.Run( () => token.IsCancellationRequested ? null : resolveLocalPath() );
		if( token.IsCancellationRequested || string.IsNullOrEmpty( localPath ) )
			return (null, null);

		byte[]? bytes = await _details.GetLocalPreviewImageAsync( localPath, token );
		if( token.IsCancellationRequested || bytes is { Length: > 0 } )
			return (bytes, localPath);

		string ext = Path.GetExtension( localPath );
		if( !string.IsNullOrEmpty( ext )
			&& PreviewImageValidator.SupportedExtensions.Contains( ext, StringComparer.OrdinalIgnoreCase ) )
		{
			bytes = await TryReadLocalImagePreviewAsync( localPath, token );
		}
		return token.IsCancellationRequested ? (null, null) : (bytes, localPath);
	}

	private static async Task<byte[]?> TryReadLocalImagePreviewAsync( string localPath, CancellationToken token )
	{
		try
		{
			FileInfo info = new( localPath );
			if( !info.Exists || info.Length is <= 0 or > PreviewImageValidator.MaxBytes )
				return null;
			byte[] data = await File.ReadAllBytesAsync( localPath, token );
			return PreviewImageValidator.Validate( data ) is null ? data : null;
		}
		catch( OperationCanceledException )
		{
			return null;
		}
		catch( Exception ex )
		{
			HackLogger.Debug( "Preview", $"Could not read local image preview '{localPath}': {ex.Message}" );
			return null;
		}
	}

	private async Task LoadDetailsAsync( EntryRow? entry, string actionLabel )
	{
		if( IsDisposed )
			return;
		if( entry is null || !_isDetailsPaneVisible || DetailStore.IsTabLoaded( SelectedDetailTab, entry ) )
		{
			CtsHelper.CancelAndDispose( ref _detailsCancellation );
			IsDetailsLoading = false;
			return;
		}

		await RunSlotLoadAsync( ref _detailsCancellation, async token =>
		{
			IsDetailsLoading = true;
			try
			{
				await DetailStore.LoadTabAsync( SelectedDetailTab, entry, token, () => !IsDisposed );
			}
			finally
			{
				if( !token.IsCancellationRequested && !IsDisposed )
					IsDetailsLoading = false;
			}
		}, $"{actionLabel} ({SelectedDetailTab}) for '{entry.Name}'" );
	}

	private async Task LoadPreviewCoreAsync(
		bool hasTarget,
		Func<CancellationToken, Task<EntryPreview?>> fetchPreview,
		string errorContext )
	{
		if( IsDisposed )
			return;

		int generation = Interlocked.Increment( ref _previewVersionGeneration );
		Preview = null;
		if( !hasTarget || !_isPreviewPaneVisible )
		{
			CtsHelper.CancelAndDispose( ref _previewCancellation );
			IsPreviewLoading = false;
			return;
		}
		await RunSlotLoadAsync( ref _previewCancellation, async token =>
		{
			IsPreviewLoading = true;
			try
			{
				if( token.IsCancellationRequested )
					return;
				EntryPreview? preview = await fetchPreview( token );
				if( !token.IsCancellationRequested
					&& !IsDisposed
					&& generation == Volatile.Read( ref _previewVersionGeneration )
					&& preview is not null )
				{
					Preview = preview;
				}
			}
			finally
			{
				if( !IsDisposed && generation == Volatile.Read( ref _previewVersionGeneration ) )
					IsPreviewLoading = false;
			}
		}, $"Loading preview for {errorContext}" );
	}

	private async Task UploadPreviewImageCoreAsync()
	{
		if( _pickers is null || IsDisposed || !await EnsureNotLockedAsync( "Upload Preview Image" ) )
			return;

		EntryRow? entry = SelectedEntries is [ { } single ] ? single : null;
		int? targetVersionId = entry is null ? null
			: SelectedHistory?.Version is int histId and > 0 ? histId
			: entry.LatestId is int latestId and > 0 ? latestId
			: null;
		if( targetVersionId is not int versionId )
		{
			await Dialogs.ShowMessageAsync(
				"Select a single committed file (or a version in History) to upload a preview image.",
				"Upload Preview Image", MessageBoxButtons.OK, MessageBoxIcon.Information );
			return;
		}

		string? filePath = await _pickers.PickOpenFileAsync( PreviewImageValidator.SupportedExtensions );
		if( string.IsNullOrEmpty( filePath ) || IsDisposed )
			return;

		byte[] bytes;
		try
		{
			bytes = await File.ReadAllBytesAsync( filePath, _pageCancellation.Token );
		}
		catch( OperationCanceledException )
		{
			return;
		}
		catch( Exception ex )
		{
			await Dialogs.ShowMessageAsync(
				$"Could not read the selected image: {ex.Message}",
				"Upload Preview Image",
				MessageBoxButtons.OK,
				MessageBoxIcon.Error );
			return;
		}

		if( await Task.Run( () => PreviewImageValidator.Validate( bytes ), _pageCancellation.Token ) is { } validationError )
		{
			await Dialogs.ShowMessageAsync( validationError, "Invalid Image", MessageBoxButtons.OK, MessageBoxIcon.Warning );
			return;
		}

		PdmResult<PreviewUploadOutcomeDto> result = default!;
		if( !await RunSerializedOperationAsync( "Upload Preview Image", async () =>
			result = await _workflow.UploadPreviewImageAsync(
				new UploadPreviewImageCommand( versionId, ImageBytes: bytes ),
				CancellationToken.None ) ) )
			return;
		if( !result.IsSuccess || result.Value is not { Uploaded: true } )
		{
			await Dialogs.ShowMessageAsync(
				result.Error?.Message ?? "Could not upload the preview image.",
				"Upload Preview Image",
				MessageBoxButtons.OK,
				MessageBoxIcon.Error );
			return;
		}

		Preview = new EntryPreview( bytes, null );
		Reporter.Log( StatusMessage.SUCCESS, $"Updated preview image for {entry?.Name ?? $"version {versionId}"} (v{versionId})." );
	}
}
