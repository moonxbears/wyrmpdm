using System;

using HackPDM.Infrastructure;
using HackPDM.UI.Kernel.Contracts;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace HackPDM.FileManager;

/// <summary>
/// Coordinates the File Manager preview well with an optional <see cref="IPreviewHost"/>
/// (inline-only in Lite; pop-out PiP window in Full).
/// </summary>
internal sealed class PreviewHostController : IDisposable
{
	private readonly IPreviewHost? _previewHost;
	private readonly Func<PreviewSnapshot> _getSnapshot;
	private readonly Action _onPopOutStateChanged;
	private bool _subscribed;
	private bool _disposed;

	public PreviewHostController(
		IPreviewHost? previewHost,
		Func<PreviewSnapshot> getSnapshot,
		Action onPopOutStateChanged )
	{
		_previewHost = previewHost;
		_getSnapshot = getSnapshot;
		_onPopOutStateChanged = onPopOutStateChanged;
		if( _previewHost is not null )
		{
			_previewHost.PopOutStateChanged += HandlePopOutStateChanged;
			_subscribed = true;
		}
	}

	public bool IsPoppedOut => _previewHost?.IsPoppedOut == true;

	public void AttachHeaderSlot( ContentPresenter? slot )
	{
		if( slot is null || _disposed )
			return;
		UIElement? action = _previewHost?.CreateHeaderAction( _getSnapshot );
		slot.Content = action;
		slot.Visibility = ( action is not null ).ToVisibility();
	}

	public void SyncPreview()
	{
		if( _disposed )
			return;
		_previewHost?.UpdatePreview( _getSnapshot() );
	}

	public void ClosePopOut() => _previewHost?.ClosePopOut();

	public void Dispose()
	{
		if( _disposed )
			return;
		_disposed = true;
		if( _previewHost is not null && _subscribed )
		{
			_previewHost.PopOutStateChanged -= HandlePopOutStateChanged;
			_subscribed = false;
		}
		_previewHost?.ClosePopOut();
	}

	private void HandlePopOutStateChanged() => _onPopOutStateChanged();
}
