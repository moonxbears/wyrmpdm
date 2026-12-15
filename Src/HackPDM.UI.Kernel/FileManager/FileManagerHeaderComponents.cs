using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Controls;
using HackPDM.Core.Configuration;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;
using HackPDM.Infrastructure;
using HackPDM.Presentation.Commands;
using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.FileManager;
using HackPDM.Presentation.Pipelines;
using HackPDM.UI.Contracts;
using HackPDM.UI.Kernel.Hosting;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace HackPDM.FileManager;

/// <summary>Factory creating the File Manager left-header folders-pane toggle button.</summary>
internal sealed class ToggleFoldersComponentFactory : IComponentFactory<FileManagerToolbarContext>
{
	public string FactoryKey => FileManagerKernelDefaults.HeaderToggleFoldersId;

	public UIElement CreateElement( FileManagerToolbarContext context )
	{
		ArgumentNullException.ThrowIfNull( context );
		FileManagerViewController? controller = context.Services.GetOptional<FileManagerViewController>();
		ICommandDispatcher commands = context.Services.Commands;

		FontIcon icon = new() { FontSize = 18, Glyph = "\uE700" };
		ToggleButton toggle = new()
		{
			Content = icon,
			IsChecked = controller?.GetLayoutSettings()?.ShowFoldersPane ?? true,
		};
		if( StyleResolver.TryGet( "IconToggleButtonStyle" ) is { } style ) {
			toggle.Style = style;
		}
		ToolTipService.SetToolTip( toggle, "Show or hide folder tree panel" );

		bool syncing = false;
		void SyncState()
		{
			bool shown = controller?.GetLayoutSettings()?.ShowFoldersPane ?? true;
			syncing = true;
			try {
				if( toggle.IsChecked != shown ) {
					toggle.IsChecked = shown;
				}
				if( shown && ThemeResources.TryGetBrush<Brush>( "PrimaryBrush" ) is { } primary ) {
					icon.Foreground = primary;
				} else {
					icon.ClearValue( IconElement.ForegroundProperty );
				}
			} finally {
				syncing = false;
			}
		}

		UiSubscriptionScope scope = new();
		RoutedEventHandler onClick = async ( _, _ ) =>
		{
			if( syncing ) {
				return;
			}
			try {
				if( commands.CanExecute( FileManagerKernelDefaults.CmdToggleFoldersPane, context ) ) {
					await commands.ExecuteAsync( FileManagerKernelDefaults.CmdToggleFoldersPane, context, context.LifetimeToken );
				}
			} catch( OperationCanceledException ) {
			} catch( Exception ex ) {
				HackLogger.Warn( "FileManager", $"Toggle folders pane failed: {ex.Message}", ex );
			}
			SyncState();
		};
		RoutedEventHandler onLoaded = ( _, _ ) =>
		{
			scope.Clear();
			toggle.Click += onClick;
			scope.Add( () => toggle.Click -= onClick );
			if( controller is not null ) {
				controller.ChromeStateChanged += SyncState;
				scope.Add( () => controller.ChromeStateChanged -= SyncState );
			}
			if( ThemeBrushCache.ActiveInstance is { } cache ) {
				_ = scope.Add( cache.Subscribe( SyncState ) );
			}
			SyncState();
		};
		RoutedEventHandler onUnloaded = ( _, _ ) => scope.Clear();

		toggle.Loaded += onLoaded;
		toggle.Unloaded += onUnloaded;
		SyncState();
		return toggle;
	}
}

/// <summary>Factory creating the File Manager header origin-status pill (<c>[• Synced]</c>).</summary>
internal sealed class OriginPillComponentFactory : IComponentFactory<FileManagerToolbarContext>
{
	public string FactoryKey => FileManagerKernelDefaults.HeaderOriginPillId;

	public UIElement CreateElement( FileManagerToolbarContext context )
	{
		ArgumentNullException.ThrowIfNull( context );
		FileManagerViewController? controller = context.Services.GetOptional<FileManagerViewController>();

		Ellipse dot = new()
		{
			Width = 8,
			Height = 8,
			VerticalAlignment = VerticalAlignment.Center,
		};
		TextBlock label = new()
		{
			VerticalAlignment = VerticalAlignment.Center,
		};
		if( StyleResolver.TryGet( "HackToolbarLabelStyle" ) is { } labelStyle ) {
			label.Style = labelStyle;
		}
		if( ThemeResources.TryGetBrush<Brush>( "OnSurfaceBrush" ) is { } fg ) {
			label.Foreground = fg;
		}

		StackPanel inner = new()
		{
			VerticalAlignment = VerticalAlignment.Center,
			Orientation = Orientation.Horizontal,
			Spacing = 8,
		};
		inner.Children.Add( dot );
		inner.Children.Add( label );

		Border pill = new()
		{
			Height = 32,
			Padding = new Thickness( 12, 0, 16, 0 ),
			VerticalAlignment = VerticalAlignment.Center,
			BorderThickness = new Thickness( 1 ),
			CornerRadius = new CornerRadius( 8 ),
			BorderBrush = ThemeResources.TryGetBrush<Brush>( "OutlineVariantBrush" ),
			Visibility = Visibility.Collapsed,
			Child = inner,
		};

		void SyncState()
		{
			if( controller?.GetCurrentFolderSnapshot() is { } snapshot ) {
				label.Text = FileManagerViewController.FormatOriginLabel( snapshot.Origin );
				if( controller.ResolveOriginBrush( snapshot.Origin ) is { } dotBrush ) {
					dot.Fill = dotBrush;
				}
				pill.Visibility = Visibility.Visible;
			} else {
				pill.Visibility = Visibility.Collapsed;
			}
		}

		UiSubscriptionScope scope = new();
		RoutedEventHandler onLoaded = ( _, _ ) =>
		{
			scope.Clear();
			if( controller is not null ) {
				controller.ChromeStateChanged += SyncState;
				scope.Add( () => controller.ChromeStateChanged -= SyncState );
			}
			if( ThemeBrushCache.ActiveInstance is { } cache ) {
				_ = scope.Add( cache.Subscribe( SyncState ) );
			}
			SyncState();
		};
		RoutedEventHandler onUnloaded = ( _, _ ) => scope.Clear();

		pill.Loaded += onLoaded;
		pill.Unloaded += onUnloaded;
		SyncState();
		return pill;
	}
}

/// <summary>Factory creating the File Manager header <c>Copy path v</c> dropdown button with copied checkmark feedback.</summary>
internal sealed class CopyPathComponentFactory : IComponentFactory<FileManagerToolbarContext>
{
	public string FactoryKey => FileManagerKernelDefaults.HeaderCopyPathId;

	public UIElement CreateElement( FileManagerToolbarContext context )
	{
		ArgumentNullException.ThrowIfNull( context );
		FileManagerViewController? controller = context.Services.GetOptional<FileManagerViewController>();

		FontIcon copyIcon = new() { FontSize = 14, Glyph = "\uE8C8" };
		TextBlock copyLabel = new() { Text = "Copy path", VerticalAlignment = VerticalAlignment.Center };
		if( StyleResolver.TryGet( "HackToolbarLabelStyle" ) is { } labelStyle ) {
			copyLabel.Style = labelStyle;
		}
		FontIcon chevron = new() { FontSize = 9, Glyph = "\uE70D", VerticalAlignment = VerticalAlignment.Center };

		StackPanel row = new() { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
		row.Children.Add( copyIcon );
		row.Children.Add( copyLabel );
		row.Children.Add( chevron );

		MenuFlyout flyout = new();
		Button button = new()
		{
			Content = row,
			Flyout = flyout,
			IsEnabled = false,
		};
		if( StyleResolver.TryGet( "TextButtonStyle" ) is { } btnStyle ) {
			button.Style = btnStyle;
		}
		ToolTipService.SetToolTip( button, "Copy current vault folder path" );

		int feedbackVersion = 0;
		void SyncEnabled()
		{
			button.IsEnabled = controller?.GetCurrentFolderSnapshot() is not null;
		}

		async void ShowCopiedFeedback()
		{
			try {
				int version = Interlocked.Increment( ref feedbackVersion );
				copyIcon.Glyph = "\uE8FB";
				copyLabel.Text = "Copied";
				if( !await CtsHelper.DelayAsync( 1400, context.LifetimeToken ) ) {
					return;
				}
				if( version == Volatile.Read( ref feedbackVersion ) ) {
					copyIcon.Glyph = "\uE8C8";
					copyLabel.Text = "Copy path";
				}
			} catch( OperationCanceledException ) {
			} catch( Exception ex ) {
				HackLogger.Debug( "FileManager", $"Copy-path feedback update failed: {ex.Message}", ex );
			}
		}

		UiSubscriptionScope scope = new();
		RoutedEventHandler onLoaded = ( _, _ ) =>
		{
			scope.Clear();
			SlotMenuHost<FileManagerToolbarContext> menuHost = SlotMenuHost.Attach(
				flyout,
				UiSlotKeys.FileManagerHeaderCopyPathMenu,
				() => context,
				context.Services,
				context.LifetimeToken );
			_ = scope.Add( menuHost );

			EventHandler<object> onOpening = ( _, _ ) =>
			{
				if( controller is null ) {
					return;
				}
				string? rel = controller.ResolveCurrentFolderPath( absolute: false );
				string? abs = controller.ResolveCurrentFolderPath( absolute: true );
				for( int i = 0; i < flyout.Items.Count; i++ ) {
					if( flyout.Items[ i ] is MenuFlyoutItem item ) {
						if( string.Equals( item.Text, "Relative Path", StringComparison.Ordinal ) ) {
							ToolTipService.SetToolTip( item, rel );
						} else if( string.Equals( item.Text, "Absolute Path", StringComparison.Ordinal ) ) {
							ToolTipService.SetToolTip( item, abs );
						}
					}
				}
			};
			flyout.Opening += onOpening;
			scope.Add( () => flyout.Opening -= onOpening );

			if( controller is not null ) {
				controller.ChromeStateChanged += SyncEnabled;
				scope.Add( () => controller.ChromeStateChanged -= SyncEnabled );
				controller.CopyFeedbackTriggered += ShowCopiedFeedback;
				scope.Add( () => controller.CopyFeedbackTriggered -= ShowCopiedFeedback );
			}
			SyncEnabled();
		};
		RoutedEventHandler onUnloaded = ( _, _ ) => scope.Clear();

		button.Loaded += onLoaded;
		button.Unloaded += onUnloaded;
		SyncEnabled();
		return button;
	}
}

/// <summary>Factory creating the File Manager header <c>N subfolders</c> jump-menu button with slot extensibility.</summary>
internal sealed class SubfoldersComponentFactory : IComponentFactory<FileManagerToolbarContext>
{
	public string FactoryKey => FileManagerKernelDefaults.HeaderSubfoldersId;

	public UIElement CreateElement( FileManagerToolbarContext context )
	{
		ArgumentNullException.ThrowIfNull( context );
		FileManagerViewController? controller = context.Services.GetOptional<FileManagerViewController>();

		TextBlock label = new() { Text = "Subfolders", VerticalAlignment = VerticalAlignment.Center };
		if( StyleResolver.TryGet( "HackToolbarLabelStyle" ) is { } labelStyle ) {
			label.Style = labelStyle;
		}

		MenuFlyout flyout = new();
		Button button = new()
		{
			Content = label,
			Flyout = flyout,
			Visibility = Visibility.Collapsed,
		};
		if( StyleResolver.TryGet( "OutlinedButtonStyle" ) is { } btnStyle ) {
			button.Style = btnStyle;
		}
		ToolTipService.SetToolTip( button, "Jump directly to a subfolder" );

		void SyncState()
		{
			int childCount = controller?.ActiveView?.SubfolderCount ?? controller?.GetSubfolderRows().Count ?? 0;
			button.Visibility = ( childCount > 0 ).ToVisibility();
			if( childCount > 0 ) {
				label.Text = $"{childCount} subfolder{( childCount == 1 ? string.Empty : "s" )}";
			}
		}

		UiSubscriptionScope scope = new();
		UiSubscriptionScope dynamicItemScope = new();
		RoutedEventHandler onLoaded = ( _, _ ) =>
		{
			scope.Clear();
			dynamicItemScope.Clear();
			SlotMenuHost<FileManagerToolbarContext> slotMenuHost = SlotMenuHost.Attach(
				flyout,
				UiSlotKeys.FileManagerHeaderSubfoldersMenu,
				() => context,
				context.Services,
				context.LifetimeToken );
			_ = scope.Add( slotMenuHost );
			_ = scope.Add( dynamicItemScope );

			EventHandler<object> onOpening = ( _, _ ) =>
			{
				dynamicItemScope.Clear();
				slotMenuHost.Rebuild();
				slotMenuHost.RefreshState();

				if( controller is null ) {
					return;
				}
				IReadOnlyList<FolderRowSnapshot> children = controller.GetSubfolderRows();
				if( children.Count == 0 ) {
					return;
				}

				bool hasSlotItems = flyout.Items.Count > 0;
				int insertAt = 0;
				for( int i = 0; i < children.Count; i++ ) {
					FolderRowSnapshot child = children[ i ];
					string originLabel = FileManagerViewController.FormatOriginLabel( child.Origin );
					string suffix = child.Origin == FolderOriginKind.Synced ? string.Empty : $"  [{originLabel}]";
					SolidColorBrush? tint = controller.ResolveOriginBrush( child.Origin );
					FontIcon folderIcon = new() { Glyph = "\uE8B7" };
					if( tint is not null ) {
						folderIcon.Foreground = tint;
					}
					MenuFlyoutItem item = new()
					{
						Text = $"{child.Name}{suffix}",
						Icon = folderIcon,
					};
					FolderNodeId capturedId = child.NodeId;
					RoutedEventHandler clickHandler = ( _, _ ) => controller.JumpToSubfolder( capturedId );
					item.Click += clickHandler;
					dynamicItemScope.Add( () => item.Click -= clickHandler );
					flyout.Items.Insert( insertAt++, item );
				}

				if( hasSlotItems ) {
					flyout.Items.Insert( insertAt, new MenuFlyoutSeparator() );
				}
			};
			flyout.Opening += onOpening;
			scope.Add( () => flyout.Opening -= onOpening );

			if( controller is not null ) {
				controller.ChromeStateChanged += SyncState;
				scope.Add( () => controller.ChromeStateChanged -= SyncState );
			}
			SyncState();
		};
		RoutedEventHandler onUnloaded = ( _, _ ) =>
		{
			dynamicItemScope.Clear();
			scope.Clear();
		};

		button.Loaded += onLoaded;
		button.Unloaded += onUnloaded;
		SyncState();
		return button;
	}
}

/// <summary>Factory creating the Skia grouped-list left summary label (<c>Grouped by Type</c>).</summary>
internal sealed class GroupBarSummaryComponentFactory : IComponentFactory<FileManagerToolbarContext>
{
	public string FactoryKey => FileManagerKernelDefaults.GroupBarSummaryId;

	public UIElement CreateElement( FileManagerToolbarContext context )
	{
		ArgumentNullException.ThrowIfNull( context );
		FileManagerViewController? controller = context.Services.GetOptional<FileManagerViewController>();

		FontIcon icon = new() { FontSize = 12, Glyph = "\uE8FD", VerticalAlignment = VerticalAlignment.Center };
		TextBlock label = new() { VerticalAlignment = VerticalAlignment.Center };
		if( StyleResolver.TryGet( "LabelMedium" ) is { } labelStyle ) {
			label.Style = labelStyle;
		}

		StackPanel panel = new()
		{
			Orientation = Orientation.Horizontal,
			VerticalAlignment = VerticalAlignment.Center,
			Spacing = 6,
			Tag = SplitBarPanel.LeftTag,
		};
		panel.Children.Add( icon );
		panel.Children.Add( label );

		void SyncText()
		{
			label.Text = controller?.ActiveViewModel?.GroupedByLabelText ?? "Grouped by Status";
		}

		UiSubscriptionScope scope = new();
		RoutedEventHandler onLoaded = ( _, _ ) =>
		{
			scope.Clear();
			if( controller is not null ) {
				controller.ChromeStateChanged += SyncText;
				scope.Add( () => controller.ChromeStateChanged -= SyncText );
			}
			SyncText();
		};
		RoutedEventHandler onUnloaded = ( _, _ ) => scope.Clear();

		panel.Loaded += onLoaded;
		panel.Unloaded += onUnloaded;
		SyncText();
		return panel;
	}
}

/// <summary>Factory creating the Skia grouped-list <c>Group by v</c> dropdown button fed dynamically by <see cref="IEntryColumnReader"/>.</summary>
internal sealed class GroupBarMenuComponentFactory : IComponentFactory<FileManagerToolbarContext>
{
	public string FactoryKey => FileManagerKernelDefaults.GroupBarMenuId;

	public UIElement CreateElement( FileManagerToolbarContext context )
	{
		ArgumentNullException.ThrowIfNull( context );
		FileManagerViewController? controller = context.Services.GetOptional<FileManagerViewController>();
		IEntryColumnReader columns = context.Services.EntryColumns;
		ICommandDispatcher commands = context.Services.Commands;

		TextBlock label = new() { Text = "Group by", VerticalAlignment = VerticalAlignment.Center };
		if( StyleResolver.TryGet( "LabelLarge" ) is { } labelStyle ) {
			label.Style = labelStyle;
		}
		FontIcon chevron = new() { FontSize = 9, Glyph = "\uE70D", VerticalAlignment = VerticalAlignment.Center };

		StackPanel content = new() { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
		content.Children.Add( label );
		content.Children.Add( chevron );

		MenuFlyout flyout = new();
		Button button = new()
		{
			Content = content,
			Flyout = flyout,
		};
		if( StyleResolver.TryGet( "GroupedBarTextButtonStyle" ) is { } btnStyle ) {
			button.Style = btnStyle;
		}
		ToolTipService.SetToolTip( button, "Choose field to group by" );

		UiSubscriptionScope scope = new();
		UiSubscriptionScope itemScope = new();
		RoutedEventHandler onLoaded = ( _, _ ) =>
		{
			scope.Clear();
			itemScope.Clear();
			_ = scope.Add( itemScope );

			EventHandler<object> onOpening = ( _, _ ) =>
			{
				itemScope.Clear();
				flyout.Items.Clear();

				string? activeField = controller?.ActiveViewModel?.ActiveGroupFieldName;
				IReadOnlyList<EntryColumnContribution> allCols = columns.GetAllColumns();
				for( int i = 0; i < allCols.Count; i++ ) {
					EntryColumnContribution col = allCols[ i ];
					if( string.Equals( col.ColumnKey, "Icon", StringComparison.OrdinalIgnoreCase ) ) {
						continue;
					}
					string fieldKey = col.ColumnKey;
					ToggleMenuFlyoutItem item = new()
					{
						Text = string.IsNullOrWhiteSpace( col.Header ) ? fieldKey : col.Header,
						IsChecked = string.Equals( activeField, fieldKey, StringComparison.OrdinalIgnoreCase ),
					};
					RoutedEventHandler clickHandler = async ( _, _ ) =>
					{
						try {
							if( commands.CanExecute( FileManagerKernelDefaults.CmdGroupBy, fieldKey ) ) {
								await commands.ExecuteAsync( FileManagerKernelDefaults.CmdGroupBy, fieldKey, context.LifetimeToken );
							}
						} catch( OperationCanceledException ) {
						} catch( Exception ex ) {
							HackLogger.Warn( "FileManager", $"GroupBy '{fieldKey}' failed: {ex.Message}", ex );
						}
					};
					item.Click += clickHandler;
					itemScope.Add( () => item.Click -= clickHandler );
					flyout.Items.Add( item );
				}
			};
			flyout.Opening += onOpening;
			scope.Add( () => flyout.Opening -= onOpening );
		};
		RoutedEventHandler onUnloaded = ( _, _ ) =>
		{
			itemScope.Clear();
			scope.Clear();
		};

		button.Loaded += onLoaded;
		button.Unloaded += onUnloaded;
		return button;
	}
}

internal static class StyleResolver
{
	public static Style? TryGet( string key )
	{
		if( Application.Current?.Resources is { } resources
			&& resources.TryGetValue( key, out object? value )
			&& value is Style style ) {
			return style;
		}
		return null;
	}
}