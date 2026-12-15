using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Pdm;
using HackPDM.Core.Services;
using HackPDM.Presentation.Configuration;
using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.FileManager;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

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
	FolderNodeId NodeId { get; }
	string? Name { get; }
	string? FullPath { get; }
	int? DirectoryId { get; }
	FolderOriginKind Origin { get; }
	int Depth { get; }
	int SiblingIndex { get; }
	bool IsLastVisibleSibling { get; }
	int BranchRevision { get; }
	bool HasChildren { get; }
	bool IsExpanded { get; }
	bool IsSelected { get; }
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

	bool TryUpdateLeadingElement( UIElement element, IFolderTreeNodeInfo nodeInfo )
	{
		return false;
	}

	bool TryUpdateTrailingElement( UIElement element, IFolderTreeNodeInfo nodeInfo )
	{
		return false;
	}

	void AttachTree( UIElement treeHost )
	{
	}

	void DetachTree( UIElement treeHost )
	{
	}

	void OnSelectionChanged( UIElement treeHost, FolderNodeId selectedNode )
	{
	}

	void OnBranchStructureChanged( UIElement treeHost, FolderNodeId selectedNode )
	{
	}

	void OnThemeOrLayoutChanged( UIElement treeHost, FolderNodeId selectedNode, bool refreshBrushes = true )
	{
	}
}

/// <summary>Immutable viewport geometry and topology snapshot passed to <see cref="IFolderTreeViewportAdorner"/>.</summary>
public readonly record struct FolderTreeViewportFrame(
	double ViewportWidth,
	double ViewportHeight,
	double RowHeight,
	double IndentWidth,
	double ChevronCenterX,
	double HorizontalOffsetPx,
	double FracOffsetY,
	int FirstVisibleRow,
	int VisibleSlotCount,
	double RasterizationScale,
	ITreeViewportTopology Topology );

/// <summary>Viewport-level folder tree adorner rendering across visible rows in a single overlay layer.</summary>
public interface IFolderTreeViewportAdorner
{
	string AdornerId { get; }
	int Priority { get; }
	UIElement CreateOverlayLayer();
	void RenderViewport( UIElement overlayLayer, in FolderTreeViewportFrame frame );
	void OnThemeChanged( UIElement overlayLayer );
}

/// <summary>Automation and test target exposing folder tree selection, expansion, and row counts.</summary>
public interface IFolderTreeAutomationTarget
{
	int TotalNodeCount { get; }
	int VisibleRowCount { get; }
	string? SelectedNodeName { get; }
	string? SelectedNodePath { get; }
	bool TrySelectByNameOrPath( string nameOrPath, out string? resolved );
	bool TrySetExpandedByNameOrPath( string nameOrPath, bool expanded, out string? resolved );
	void ExpandAll();
	void CollapseAll();
}

/// <summary>Automation and test target representing a single materialized folder tree row.</summary>
public interface IFolderTreeRowAutomationTarget
{
	string FolderName { get; }
	string FullPath { get; }
	bool IsExpanded { get; }
	bool HasChildren { get; }
	void InvokeSelect();
	void SetExpanded( bool expanded );
}

/// <summary>Logical pixel-offset scroll target supporting programmatic scrolling and touchpad session tracking.</summary>
public interface ILogicalScrollTarget
{
	double VerticalOffsetPx { get; }
	double HorizontalOffsetPx { get; }
	double ScrollableHeightPx { get; }
	double ScrollableWidthPx { get; }
	double ViewportHeightPx { get; }
	double RowHeightPx { get; }
	void ScrollToPx( double horizontalOffsetPx, double verticalOffsetPx );
	bool IsTouchpadSessionActive { get; }
	event Action? ScrollInterrupted;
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