using System;
using System.Threading.Tasks;

using HackPDM.Controls;
using HackPDM.Core.Primitives;
using HackPDM.Presentation.Configuration;
using HackPDM.Presentation.Contracts;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

using TreeView = Microsoft.UI.Xaml.Controls.TreeView;

namespace HackPDM.UI.Kernel.Contracts;

/// <summary>Theme &amp; surface-brush controller. Lite: OS Light/Dark follower; Full: Material 3 ThemeService.</summary>
public interface IThemeController : IThemeState
{
	void ApplyStartupResources( ResourceDictionary resources, ApplicationTheme requestedTheme, AppUiConfig config );
	void Attach( Window window );
	void SetHighContrastText( bool enabled );
}

/// <summary>Font family &amp; density controller. Lite: native OS font + row spacing; Full: bundled TTFs + sliders.</summary>
public interface ITypographyController : ITypographyState
{
	FontFamily CurrentFontFamily { get; }
	double EffectiveTracking { get; }

	void ApplyStartupResources( ResourceDictionary resources, AppUiConfig config );
	void Attach( Window window );
	void ApplyToElement( FrameworkElement? element );
}

/// <summary>Scroll behavior attached via <see cref="ScrollBehaviorHost.ProfileProperty"/>.</summary>
public interface IScrollBehavior
{
	IDisposable Attach( FrameworkElement host, ScrollProfile profile );
}

/// <summary>Folder tree visual decorator. Lite: NoOp; Full: TreeBranchGuides + toggle button.</summary>
public interface IFolderTreeDecorator
{
	UIElement? CreateHeaderToggle( TreeView tree, Func<TreeViewNode?> getSelectedNode );
	UIElement? CreateItemLeadingElement( TreeData nodeData );
	void OnSelectionChanged( TreeView tree, TreeViewNode? selectedNode );
	void OnBranchStructureChanged( TreeView tree, TreeViewNode? selectedNode );
	void OnThemeOrLayoutChanged( TreeView tree, TreeViewNode? selectedNode, bool refreshBrushes = true );
}

public sealed record PreviewSnapshot( ImageSource? Image, string StatusText, string Title );

/// <summary>Preview pane host &amp; optional pop-out window. Lite: InlinePreviewHost; Full: PipPreviewHost.</summary>
public interface IPreviewHost : IDisposable
{
	bool SupportsPopOut { get; }
	bool IsPoppedOut { get; }
	event Action? PopOutStateChanged;

	UIElement? CreateHeaderAction( Func<PreviewSnapshot> getCurrentSnapshot );
	void UpdatePreview( PreviewSnapshot snapshot );
	void ClosePopOut();
}

/// <summary>Optional custom element factory for typed UI slots.</summary>
public interface IUiSlotElementFactory<in TContext>
{
	UIElement? CreateElement( TContext context );
}
