using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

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

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( ShowDetailsLoadingOverlay ), nameof( ShowDetailsEmptyState ) )]
	public partial bool HasDetailsError { get; set; }

	[ObservableProperty] public partial string DetailsErrorMessage { get; set; } = string.Empty;

	[ObservableProperty] public partial string DetailsLoadingStatus { get; set; } = "Loading details…";

	public bool ShowDetailsLoadingOverlay => this.IsDetailsLoading && !this.HasDetailsError;

	public bool ShowDetailsEmptyState {
		get {
			if( this.IsDetailsLoading || this.HasDetailsError ) {
				return false;
			}
			string? tabName = this.SelectedDetailTab;
			if( this._currentDetailEntry is not { } entry ) {
				return tabName is null || this.DetailStore.IsTabRegistered( tabName );
			}
			return this.DetailStore.IsTabRegistered( tabName )
				&& this.DetailStore.IsTabLoaded( tabName, entry )
				&& this.DetailStore.GetTabItemCount( tabName ) == 0;
		}
	}

	public string DetailsEmptyMessage => this._currentDetailEntry is null
		? "Select a file to view details."
		: this.SelectedDetailTab switch {
			PdmConstants.ParentTab => this.DetailStore.WhereUsedAllVersions
				? "No parent assemblies reference any version of this file."
				: "No parent assemblies reference the latest version of this file.",
			PdmConstants.ChildTab => "No child components or referenced files found.",
			PdmConstants.PropertiesTab => "No custom properties found for this file.",
			PdmConstants.HistoryTab => "No version history found on server.",
			PdmConstants.InfoTab => "No version metadata found on server.",
			_ => "No details available.",
		};

	partial void OnIsDetailsLoadingChanged( bool value )
	{
		this.NotifyDetailsPresentationChanged();
	}

	public void NotifyDetailsPresentationChanged()
	{
		this.OnPropertyChanged( nameof( this.ShowDetailsLoadingOverlay ) );
		this.OnPropertyChanged( nameof( this.ShowDetailsEmptyState ) );
		this.OnPropertyChanged( nameof( this.DetailsEmptyMessage ) );
	}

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
		} else if( detailsShown ) {
			this.NotifyDetailsPresentationChanged();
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
		CtsHelper.CancelAndDispose( ref this._detailsCancellation );
		this.IsDetailsLoading = false;
		this._currentDetailEntry = null;
		this._previewLoadedForCurrent = false;
		this.ClearDetailsError();
		this.ClearDetailCollections();
		this.NotifyDetailsPresentationChanged();
	}

	private void ClearDetailsError()
	{
		this.HasDetailsError = false;
		this.DetailsErrorMessage = string.Empty;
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
		if( this.IsDisposed ) {
			return;
		}
		if( entry is null && this._currentDetailEntry is null && !this.HasDetailsError && !this.IsDetailsLoading ) {
			this.NotifyDetailsPresentationChanged();
			return;
		}
		this._currentDetailEntry = entry;
		this._previewLoadedForCurrent = false;
		this.ClearDetailsError();
		this.ClearDetailCollections();
		this.NotifyDetailsPresentationChanged();
		await Task.WhenAll(
			this.LoadDetailsAsync( entry, "Loading details" ),
			this.LoadEntryPreviewAsync( entry ) );
	}

	public Task LoadSelectedDetailTabAsync( EntryRow? entry )
	{
		this.ClearDetailsError();
		this.NotifyDetailsPresentationChanged();
		return this.LoadDetailsAsync( entry, "Switching detail tab" );
	}

	public Task SetWhereUsedAllVersionsAsync( bool allVersions )
	{
		_ = this.DetailStore.SetWhereUsedAllVersions( allVersions );
		if( this.IsDisposed
			|| this._currentDetailEntry is not { } entry
			|| !string.Equals( this.SelectedDetailTab, PdmConstants.ParentTab, StringComparison.Ordinal ) ) {
			this.NotifyDetailsPresentationChanged();
			return Task.CompletedTask;
		}
		this.ClearDetailsError();
		return this.LoadDetailsAsync( entry, "Updating Where Used scope" );
	}

	[RelayCommand]
	private Task RetryDetailsAsync()
	{
		if( this.IsDisposed || this._currentDetailEntry is not { } entry ) {
			return Task.CompletedTask;
		}
		if( !string.IsNullOrWhiteSpace( this.SelectedDetailTab ) ) {
			this.DetailStore.InvalidateTab( this.SelectedDetailTab );
		}
		this.ClearDetailsError();
		return this.LoadDetailsAsync( entry, "Retrying details" );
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

			byte[]? fallbackRemote = versionId is > 0
				? await Task.Run( async () => await this._details.GetPreviewImageAsync( versionId.Value, token ).ConfigureAwait( false ), token )
				: null;
			return token.IsCancellationRequested ? (null, null) : (fallbackRemote, localPath);
		}

		byte[]? bytes = versionId is > 0
			? await Task.Run( async () => await this._details.GetPreviewImageAsync( versionId.Value, token ).ConfigureAwait( false ), token )
			: null;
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

		byte[]? bytes = await Task.Run( async () => await this._details.GetLocalPreviewImageAsync( localPath, token ).ConfigureAwait( false ), token );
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
			return await Task.Run( () => {
				token.ThrowIfCancellationRequested();
				FileInfo info = new( localPath );
				if( !info.Exists || info.Length is <= 0 or > PreviewImageValidator.MaxBytes ) {
					return null;
				}
				byte[] data = File.ReadAllBytes( localPath );
				return PreviewImageValidator.Validate( data ) is null ? data : null;
			}, token );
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
		string? tabName = this.SelectedDetailTab;
		if( entry is null
			|| !this._isDetailsPaneVisible
			|| string.IsNullOrWhiteSpace( tabName )
			|| !this.DetailStore.IsTabRegistered( tabName )
			|| this.DetailStore.IsTabLoaded( tabName, entry ) ) {
			CtsHelper.CancelAndDispose( ref this._detailsCancellation );
			this.IsDetailsLoading = false;
			this.ClearDetailsError();
			this.NotifyDetailsPresentationChanged();
			return;
		}

		await this.RunSlotLoadAsync( ref this._detailsCancellation, async token => {
			bool IsCurrentTarget() =>
				!token.IsCancellationRequested
				&& !this.IsDisposed
				&& ReferenceEquals( this._currentDetailEntry, entry )
				&& string.Equals( this.SelectedDetailTab, tabName, StringComparison.Ordinal );

			this.DetailsLoadingStatus = $"Loading {FormatDetailTabTitle( tabName )}…";
			this.ClearDetailsError();
			this.IsDetailsLoading = true;
			try {
				await this.DetailStore.LoadTabAsync( tabName, entry, token, IsCurrentTarget );
			} catch( OperationCanceledException ) {
			} catch( ObjectDisposedException ) {
			} catch( Exception ex ) {
				if( IsCurrentTarget() ) {
					HackLogger.Warn( "FileManager", $"{actionLabel} ({tabName}) for '{entry.Name}' failed: {ex.Message}", ex );
					this.HasDetailsError = true;
					this.DetailsErrorMessage = $"Failed to load {FormatDetailTabTitle( tabName )} for '{entry.Name}': {ex.Message}";
				}
			} finally {
				if( IsCurrentTarget() ) {
					this.IsDetailsLoading = false;
					this.NotifyDetailsPresentationChanged();
				}
			}
		}, $"{actionLabel} ({tabName}) for '{entry.Name}'" );
	}

	private static string FormatDetailTabTitle( string? tabName )
	{
		return tabName switch {
			PdmConstants.HistoryTab => "History",
			PdmConstants.ParentTab => "Where Used",
			PdmConstants.ChildTab => "Dependents",
			PdmConstants.PropertiesTab => "Properties",
			PdmConstants.InfoTab => "Info",
			_ => string.IsNullOrWhiteSpace( tabName ) ? "Details" : tabName,
		};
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