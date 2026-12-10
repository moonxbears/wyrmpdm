using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Configuration;
using HackPDM.Core.Services;
using HackPDM.Infrastructure;
using HackPDM.UI.Contracts;
using HackPDM.UI.Kernel.Hosting;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace HackPDM.FileManager;

/// <summary>
/// Coordinates the File Manager preview well with priority-ordered <see cref="IPreviewRendererRegistry"/>,
/// multi-registered <see cref="IPreviewActionProvider"/> header actions, and optional <see cref="IPreviewHost"/> pop-out.
/// </summary>
internal sealed class PreviewHostController : IDisposable
{
	private readonly IPreviewHost? _previewHost;
	private readonly IPreviewRendererRegistry? _rendererRegistry;
	private readonly List<IPreviewActionProvider> _actionProviders = [];
	private readonly Func<PreviewSnapshot> _getSnapshot;
	private readonly Action _onPopOutStateChanged;
	private readonly UiSubscriptionScope _scope = new();
	private bool _disposed;

	public PreviewHostController(
		IPreviewHost? previewHost,
		IPreviewRendererRegistry? rendererRegistry,
		IEnumerable<IPreviewActionProvider>? actionProviders,
		Func<PreviewSnapshot> getSnapshot,
		Action onPopOutStateChanged )
	{
		ArgumentNullException.ThrowIfNull( getSnapshot );
		ArgumentNullException.ThrowIfNull( onPopOutStateChanged );

		this._previewHost = previewHost;
		this._rendererRegistry = rendererRegistry;
		this._getSnapshot = getSnapshot;
		this._onPopOutStateChanged = onPopOutStateChanged;

		if( actionProviders is not null ) {
			this._actionProviders.AddRange( actionProviders );
			this._actionProviders.Sort( static ( a, b ) => {
				int cmp = a.Priority.CompareTo( b.Priority );
				return cmp != 0 ? cmp : string.Compare( a.ProviderId, b.ProviderId, StringComparison.Ordinal );
			} );
		}

		if( this._previewHost is not null ) {
			this._previewHost.PopOutStateChanged += this.HandlePopOutStateChanged;
			this._scope.Add( () => this._previewHost.PopOutStateChanged -= this.HandlePopOutStateChanged );
		}
	}

	public bool IsPoppedOut => this._previewHost?.IsPoppedOut == true;

	/// <summary>
	/// Populates header action elements from all registered <see cref="IPreviewActionProvider"/>s
	/// plus the optional <see cref="IPreviewHost"/> pop-out action without single-winner blockage.
	/// </summary>
	public void AttachHeaderActions( Panel? container )
	{
		if( container is null || this._disposed ) {
			return;
		}
		container.Children.Clear();

		for( int i = 0; i < this._actionProviders.Count; i++ ) {
			if( this._actionProviders[ i ].CreateHeaderAction( this._getSnapshot ) is { } provided ) {
				container.Children.Add( provided );
			}
		}

		if( this._previewHost?.CreateHeaderAction( this._getSnapshot ) is { } hostAction ) {
			container.Children.Add( hostAction );
		}

		container.Visibility = ( container.Children.Count > 0 ).ToVisibility();
	}

	/// <summary>
	/// Attempts to resolve and materialize a custom <see cref="IPreviewRenderer"/> view for <paramref name="entry"/>.
	/// Returns <see langword="null"/> when only default raster/fallback image rendering applies.
	/// </summary>
	public async Task<UIElement?> TryCreateCustomPreviewAsync( EntryRow? entry, byte[]? previewBytes, CancellationToken ct )
	{
		if( this._disposed || entry is null || this._rendererRegistry is null ) {
			return null;
		}

		IPreviewRenderer? renderer = this._rendererRegistry.Resolve( entry, previewBytes );
		if( renderer is null
			|| string.Equals( renderer.RendererId, "kernel.preview.rasterImage", StringComparison.Ordinal )
			|| string.Equals( renderer.RendererId, "kernel.preview.fileIconFallback", StringComparison.Ordinal ) ) {
			return null;
		}

		try {
			return await renderer.CreateViewAsync( entry, previewBytes, ct );
		} catch( OperationCanceledException ) {
			return null;
		} catch( Exception ex ) {
			HackLogger.Warn( "Preview", $"Custom preview renderer '{renderer.RendererId}' failed: {ex.Message}", ex );
			return null;
		}
	}

	public void SyncPreview()
	{
		if( this._disposed ) {
			return;
		}
		this._previewHost?.UpdatePreview( this._getSnapshot() );
	}

	public void ClosePopOut()
	{
		this._previewHost?.ClosePopOut();
	}

	public void Dispose()
	{
		if( this._disposed ) {
			return;
		}
		this._disposed = true;
		this._scope.Dispose();
		this._previewHost?.ClosePopOut();
	}

	private void HandlePopOutStateChanged()
	{
		this._onPopOutStateChanged();
	}
}