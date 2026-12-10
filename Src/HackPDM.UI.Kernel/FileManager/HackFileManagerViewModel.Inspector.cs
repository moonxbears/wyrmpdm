using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Configuration;
using HackPDM.Core.Contracts;
using HackPDM.Core.Pdm;
using HackPDM.Core.Primitives;
using HackPDM.Core.Services;
using HackPDM.Infrastructure;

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

	internal bool IsClearingDetails => this._isClearingDetails;
	public EntryRow? CurrentDetailEntry => this._currentDetailEntry;

	public void SetInspectorVisibility( bool showDetails, bool showPreview )
	{
		bool detailsShown = !this._isDetailsPaneVisible && showDetails;
		bool previewShown = !this._isPreviewPaneVisible && showPreview;
		this._isDetailsPaneVisible = showDetails;
		this._isPreviewPaneVisible = showPreview;
		if( this.IsDisposed || this._currentDetailEntry is not { } entry ) {
			return;
		}
		if( detailsShown && !this.DetailStore.IsTabLoaded( this.SelectedDetailTab, entry ) ) {
			_ = this.LoadDetailsAsync( entry, "Loading details" );
		}
		if( previewShown && !this._previewLoadedForCurrent ) {
			_ = this.LoadEntryPreviewAsync( entry );
		}
	}

	private void DisposeInspector()
	{
		CtsHelper.CancelAndDispose( ref this._detailsCancellation );
		CtsHelper.CancelAndDispose( ref this._previewCancellation );
	}

	public void ClearDetails()
	{
		this._currentDetailEntry = null;
		this._previewLoadedForCurrent = false;
		this.ClearDetailCollections();
	}

	private void ClearDetailCollections()
	{
		UiGuards.RunSuppressed( ref this._isClearingDetails, () => {
			this.SelectedHistory = null;
			this.DetailStore.Clear();
		} );
	}

	public async Task ShowEntryDetailsAsync( EntryRow? entry )
	{
		if( this.IsDisposed || ( entry is null && this._currentDetailEntry is null ) ) {
			return;
		}
		this._currentDetailEntry = entry;
		this._previewLoadedForCurrent = false;
		this.ClearDetailCollections();
		await Task.WhenAll(
			this.LoadDetailsAsync( entry, "Loading details" ),
			this.LoadEntryPreviewAsync( entry ) );
	}

	public Task LoadSelectedDetailTabAsync( EntryRow? entry )
	{
		return this.LoadDetailsAsync( entry, "Switching detail tab" );
	}

	public Task SetWhereUsedAllVersionsAsync( bool allVersions )
	{
		_ = this.DetailStore.SetWhereUsedAllVersions( allVersions );
		if( this.IsDisposed
			|| this._currentDetailEntry is not { } entry
			|| !string.Equals( this.SelectedDetailTab, PdmConstants.ParentTab, StringComparison.Ordinal ) ) {
			return Task.CompletedTask;
		}
		return this.LoadDetailsAsync( entry, "Updating Where Used scope" );
	}

	public Task PreviewVersionAsync( int? versionId, string? localPath = null )
	{
		return this.LoadPreviewCoreAsync(
			versionId is > 0 || !string.IsNullOrEmpty( localPath ),
			async token => {
				(byte[]? bytes, string? resolvedLocal) = await this.FetchPreviewBytesAsync(
					versionId,
					() => !string.IsNullOrEmpty( localPath ) && File.Exists( localPath ) ? localPath : null,
					preferLocal: false,
					token );
				return bytes is { Length: > 0 }
					? new EntryPreview( bytes, null )
					: !string.IsNullOrEmpty( resolvedLocal ) ? new EntryPreview( null, resolvedLocal ) : null;
			},
			$"version {versionId}" );
	}

	private Task LoadEntryPreviewAsync( EntryRow? entry )
	{
		return this.LoadPreviewCoreAsync(
			entry is not null,
			async token => {
				bool preferLocal = entry!.Status is FileStatus.Lo or FileStatus.Cm or FileStatus.Lm;
				(byte[]? image, string? localPath) = await this.FetchPreviewBytesAsync(
					entry.LatestId,
					() => entry.LocalFile is { Exists: true } local ? local.FullName : null,
					preferLocal,
					token );
				if( !token.IsCancellationRequested && ReferenceEquals( this._currentDetailEntry, entry ) ) {
					this._previewLoadedForCurrent = true;
				}
				return image is { Length: > 0 }
					? new EntryPreview( image, null )
					: !string.IsNullOrEmpty( localPath ) ? new EntryPreview( null, localPath ) : null;
			},
			$"'{entry?.Name}'" );
	}

	private async Task<(byte[]? Bytes, string? LocalPath)> FetchPreviewBytesAsync(
		int? versionId,
		Func<string?> resolveLocalPath,
		bool preferLocal,
		CancellationToken token )
	{
		if( token.IsCancellationRequested ) {
			return (null, null);
		}

		if( preferLocal ) {
			(byte[]? localBytes, string? localPath) = await this.TryFetchLocalPreviewAsync( resolveLocalPath, token );
			if( token.IsCancellationRequested ) {
				return (null, null);
			}
			if( localBytes is { Length: > 0 } ) {
				return (localBytes, localPath);
			}

			byte[]? fallbackRemote = versionId is > 0 ? await this._details.GetPreviewImageAsync( versionId.Value, token ) : null;
			return token.IsCancellationRequested ? (null, null) : (fallbackRemote, localPath);
		}

		byte[]? bytes = versionId is > 0 ? await this._details.GetPreviewImageAsync( versionId.Value, token ) : null;
		if( token.IsCancellationRequested ) {
			return (null, null);
		}
		if( bytes is { Length: > 0 } ) {
			return (bytes, null);
		}

		(byte[]? fallbackLocal, string? resolvedPath) = await this.TryFetchLocalPreviewAsync( resolveLocalPath, token );
		return token.IsCancellationRequested ? (null, null) : (fallbackLocal, resolvedPath);
	}

	private async Task<(byte[]? Bytes, string? LocalPath)> TryFetchLocalPreviewAsync(
		Func<string?> resolveLocalPath,
		CancellationToken token )
	{
		string? localPath = await Task.Run( () => token.IsCancellationRequested ? null : resolveLocalPath() );
		if( token.IsCancellationRequested || string.IsNullOrEmpty( localPath ) ) {
			return (null, null);
		}

		byte[]? bytes = await this._details.GetLocalPreviewImageAsync( localPath, token );
		if( token.IsCancellationRequested || bytes is { Length: > 0 } ) {
			return (bytes, localPath);
		}

		string ext = Path.GetExtension( localPath );
		if( !string.IsNullOrEmpty( ext )
			&& PreviewImageValidator.SupportedExtensions.Contains( ext, StringComparer.OrdinalIgnoreCase ) ) {
			bytes = await TryReadLocalImagePreviewAsync( localPath, token );
		}
		return token.IsCancellationRequested ? (null, null) : (bytes, localPath);
	}

	private static async Task<byte[]?> TryReadLocalImagePreviewAsync( string localPath, CancellationToken token )
	{
		try {
			FileInfo info = new( localPath );
			if( !info.Exists || info.Length is <= 0 or > PreviewImageValidator.MaxBytes ) {
				return null;
			}
			byte[] data = await File.ReadAllBytesAsync( localPath, token );
			return PreviewImageValidator.Validate( data ) is null ? data : null;
		} catch( OperationCanceledException ) {
			return null;
		} catch( Exception ex ) {
			HackLogger.Debug( "Preview", $"Could not read local image preview '{localPath}': {ex.Message}" );
			return null;
		}
	}

	private async Task LoadDetailsAsync( EntryRow? entry, string actionLabel )
	{
		if( this.IsDisposed ) {
			return;
		}
		if( entry is null || !this._isDetailsPaneVisible || this.DetailStore.IsTabLoaded( this.SelectedDetailTab, entry ) ) {
			CtsHelper.CancelAndDispose( ref this._detailsCancellation );
			this.IsDetailsLoading = false;
			return;
		}

		await this.RunSlotLoadAsync( ref this._detailsCancellation, async token => {
			this.IsDetailsLoading = true;
			try {
				await this.DetailStore.LoadTabAsync( this.SelectedDetailTab, entry, token, () => !this.IsDisposed );
			} finally {
				if( !token.IsCancellationRequested && !this.IsDisposed ) {
					this.IsDetailsLoading = false;
				}
			}
		}, $"{actionLabel} ({this.SelectedDetailTab}) for '{entry.Name}'" );
	}

	private async Task LoadPreviewCoreAsync(
		bool hasTarget,
		Func<CancellationToken, Task<EntryPreview?>> fetchPreview,
		string errorContext )
	{
		if( this.IsDisposed ) {
			return;
		}

		int generation = Interlocked.Increment( ref this._previewVersionGeneration );
		this.Preview = null;
		if( !hasTarget || !this._isPreviewPaneVisible ) {
			CtsHelper.CancelAndDispose( ref this._previewCancellation );
			this.IsPreviewLoading = false;
			return;
		}
		await this.RunSlotLoadAsync( ref this._previewCancellation, async token => {
			this.IsPreviewLoading = true;
			try {
				if( token.IsCancellationRequested ) {
					return;
				}
				EntryPreview? preview = await fetchPreview( token );
				if( !token.IsCancellationRequested
					&& !this.IsDisposed
					&& generation == Volatile.Read( ref this._previewVersionGeneration )
					&& preview is not null ) {
					this.Preview = preview;
				}
			} finally {
				if( !this.IsDisposed && generation == Volatile.Read( ref this._previewVersionGeneration ) ) {
					this.IsPreviewLoading = false;
				}
			}
		}, $"Loading preview for {errorContext}" );
	}

	private async Task UploadPreviewImageCoreAsync()
	{
		if( this._pickers is null || this.IsDisposed || !await this.EnsureNotLockedAsync( "Upload Preview Image" ) ) {
			return;
		}

		EntryRow? entry = this.SelectedEntries is [ { } single ] ? single : null;
		int? targetVersionId = entry is null ? null
			: this.SelectedHistory?.Version is int histId and > 0 ? histId
			: entry.LatestId is int latestId and > 0 ? latestId
			: null;
		if( targetVersionId is not int versionId ) {
			await this.Dialogs.ShowMessageAsync(
				"Select a single committed file (or a version in History) to upload a preview image.",
				"Upload Preview Image", MessageBoxButtons.OK, MessageBoxIcon.Information );
			return;
		}

		string? filePath = await this._pickers.PickOpenFileAsync( PreviewImageValidator.SupportedExtensions );
		if( string.IsNullOrEmpty( filePath ) || this.IsDisposed ) {
			return;
		}

		byte[] bytes;
		try {
			bytes = await File.ReadAllBytesAsync( filePath, this._pageCancellation.Token );
		} catch( OperationCanceledException ) {
			return;
		} catch( Exception ex ) {
			await this.Dialogs.ShowMessageAsync(
				$"Could not read the selected image: {ex.Message}",
				"Upload Preview Image",
				MessageBoxButtons.OK,
				MessageBoxIcon.Error );
			return;
		}

		if( await Task.Run( () => PreviewImageValidator.Validate( bytes ), this._pageCancellation.Token ) is { } validationError ) {
			await this.Dialogs.ShowMessageAsync( validationError, "Invalid Image", MessageBoxButtons.OK, MessageBoxIcon.Warning );
			return;
		}

		PdmResult<PreviewUploadOutcomeDto> result = default!;
		if( !await this.RunSerializedOperationAsync( "Upload Preview Image", async () =>
			result = await this._workflow.UploadPreviewImageAsync(
				new UploadPreviewImageCommand( versionId, ImageBytes: bytes ),
				CancellationToken.None ) ) ) {
			return;
		}
		if( !result.IsSuccess || result.Value is not { Uploaded: true } ) {
			await this.Dialogs.ShowMessageAsync(
				result.Error?.Message ?? "Could not upload the preview image.",
				"Upload Preview Image",
				MessageBoxButtons.OK,
				MessageBoxIcon.Error );
			return;
		}

		this.Preview = new EntryPreview( bytes, null );
		this.Reporter.Log( StatusMessage.SUCCESS, $"Updated preview image for {entry?.Name ?? $"version {versionId}"} (v{versionId})." );
	}
}