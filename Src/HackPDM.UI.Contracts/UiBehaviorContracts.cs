using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Services;
using HackPDM.Presentation.Configuration;
using HackPDM.Presentation.Contracts;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

using TreeView = Microsoft.UI.Xaml.Controls.TreeView;

namespace HackPDM.UI.Contracts;

/// <summary>Theme and surface-brush controller applied to windows and startup resource dictionaries.</summary>
public interface IThemeController : IThemeState
{
	void ApplyStartupResources( ResourceDictionary resources, ApplicationTheme requestedTheme, AppUiConfig config );
	void Attach( Window window );
	void Detach( Window window )
	{
	}
	void SetHighContrastText( bool enabled );
	void NotifyResourcesChanged()
	{
	}
}

/// <summary>Font family, sizing, and tracking controller applied to windows and visual subtrees.</summary>
public interface ITypographyController : ITypographyState
{
	FontFamily CurrentFontFamily { get; }
	double EffectiveTracking { get; }

	void ApplyStartupResources( ResourceDictionary resources, AppUiConfig config );
	void Attach( Window window );
	void Detach( Window window )
	{
	}
	void ApplyToElement( FrameworkElement? element );
}

/// <summary>Pluggable scrolling behavior attached to scrollable hosts by <see cref="ScrollProfile"/>.</summary>
public interface IScrollBehavior
{
	IDisposable Attach( FrameworkElement host, ScrollProfile profile );
}

/// <summary>Read-only contract describing a bound folder tree node for multi-registered tree adorners.</summary>
public interface IFolderTreeNodeInfo : INotifyPropertyChanged
{
	TreeView? ParentTree { get; }
	TreeViewNode? Node { get; }
	string? Name { get; }
	string? FullPath { get; }
	int? DirectoryId { get; }
	int Depth { get; }
	int SiblingIndex { get; }
	bool IsLastSibling { get; }
	bool[] AncestorContinuations { get; }
	int BranchRevision { get; }
	bool HasSubfolders { get; }
	bool IsExpanded { get; }
	bool IsSelectedInTree { get; }
	int SubfolderCount { get; }
}

/// <summary>Multi-registered folder tree node adorner supplying leading/trailing visuals and lifecycle updates.</summary>
public interface IFolderTreeNodeAdorner
{
	string AdornerId { get; }
	int Priority { get; }

	UIElement? CreateLeadingElement( IFolderTreeNodeInfo nodeInfo )
	{
		return null;
	}

	UIElement? CreateTrailingElement( IFolderTreeNodeInfo nodeInfo )
	{
		return null;
	}

	void OnSelectionChanged( TreeView tree, TreeViewNode? selectedNode )
	{
	}

	void OnBranchStructureChanged( TreeView tree, TreeViewNode? selectedNode )
	{
	}

	void OnThemeOrLayoutChanged( TreeView tree, TreeViewNode? selectedNode, bool refreshBrushes = true )
	{
	}
}

/// <summary>Immutable snapshot describing the currently rendered entry preview.</summary>
public sealed record PreviewSnapshot(
	ImageSource? Image,
	string StatusText,
	string Title,
	EntryRow? Entry = null,
	byte[]? PreviewBytes = null );

/// <summary>Preview pane host with optional pop-out window support.</summary>
public interface IPreviewHost : IDisposable
{
	bool SupportsPopOut { get; }
	bool IsPoppedOut { get; }
	event Action? PopOutStateChanged;

	UIElement? CreateHeaderAction( Func<PreviewSnapshot> getCurrentSnapshot );
	void UpdatePreview( PreviewSnapshot snapshot );
	void ClosePopOut();
}

/// <summary>Priority-ordered preview renderer creating custom WinUI/Uno views for file entries.</summary>
public interface IPreviewRenderer
{
	string RendererId { get; }
	int Priority { get; }
	bool CanRender( EntryRow entry, byte[]? previewBytes );
	Task<UIElement> CreateViewAsync( EntryRow entry, byte[]? previewBytes, CancellationToken ct = default );
}

/// <summary>Mutable priority-ordered registry of <see cref="IPreviewRenderer"/> implementations.</summary>
public interface IPreviewRendererRegistry
{
	event Action? RenderersChanged;
	void Add( IPreviewRenderer renderer, bool allowReplace = false );
	bool Replace( string rendererId, IPreviewRenderer replacement );
	bool Remove( string rendererId );
	IReadOnlyList<IPreviewRenderer> GetAll();
	IPreviewRenderer? Resolve( EntryRow entry, byte[]? previewBytes );
}

/// <summary>Multi-registered provider supplying interactive action elements for the preview header.</summary>
public interface IPreviewActionProvider
{
	string ProviderId { get; }
	int Priority { get; }
	UIElement? CreateHeaderAction( Func<PreviewSnapshot> getCurrentSnapshot );
}