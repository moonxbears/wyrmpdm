using System;

using HackPDM.Presentation.Contracts;
using HackPDM.UI.Kernel.Contracts;

using Microsoft.UI.Xaml;

namespace HackPDM.Lite.Defaults;

/// <summary>Lite native OS scroll behavior (zero custom tweening).</summary>
public sealed class LiteScrollBehavior : IScrollBehavior
{
	public IDisposable Attach( FrameworkElement host, ScrollProfile profile ) => NoOpDisposable.Instance;

	private sealed class NoOpDisposable : IDisposable
	{
		public static readonly NoOpDisposable Instance = new();
		public void Dispose() { }
	}
}

/// <summary>Lite no-op folder tree decorator (zero branch guide overlays).</summary>
public sealed class NoOpFolderTreeDecorator : IFolderTreeDecorator
{
	public UIElement? CreateHeaderToggle( TreeView tree, Func<TreeViewNode?> getSelectedNode ) => null;
	public UIElement? CreateItemLeadingElement( HackPDM.Controls.TreeData nodeData ) => null;
	public void OnSelectionChanged( TreeView tree, TreeViewNode? selectedNode ) { }
	public void OnBranchStructureChanged( TreeView tree, TreeViewNode? selectedNode ) { }
	public void OnThemeOrLayoutChanged( TreeView tree, TreeViewNode? selectedNode, bool refreshBrushes = true ) { }
}

/// <summary>Lite inline-only preview host (no Picture-in-Picture pop-out window).</summary>
public sealed class InlinePreviewHost : IPreviewHost
{
	public bool SupportsPopOut => false;
	public bool IsPoppedOut => false;
	public event Action? PopOutStateChanged { add { } remove { } }
	public UIElement? CreateHeaderAction( Func<PreviewSnapshot> getCurrentSnapshot ) => null;
	public void UpdatePreview( PreviewSnapshot snapshot ) { }
	public void ClosePopOut() { }
	public void Dispose() { }
}
