using System;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Services;
using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.Navigation;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace HackPDM.UI.Contracts;

/// <summary>Creates custom WinUI/Uno <see cref="UIElement"/> instances for named slots without reflection.</summary>
public interface IComponentFactory<in TContext>
{
	string FactoryKey { get; }
	UIElement CreateElement( TContext context );
}

/// <summary>Wraps or decorates an existing <see cref="UIElement"/> to support composable component modification.</summary>
public interface IComponentDecorator<in TContext>
{
	string DecoratorId { get; }
	string TargetComponentId { get; }
	int Priority { get; }
	UIElement Decorate( UIElement inner, TContext context );
}

/// <summary>Registry managing keyed UI component factories and ordered component decorators.</summary>
public interface IUiComponentRegistry
{
	event Action<string>? ComponentChanged;

	void RegisterFactory<TContext>( IComponentFactory<TContext> factory, bool allowReplace = false );
	bool RemoveFactory( string factoryKey );
	bool ContainsFactory( string factoryKey );
	bool TryCreateElement<TContext>( string factoryKey, TContext context, out UIElement? element );

	void RegisterDecorator<TContext>( IComponentDecorator<TContext> decorator );
	bool RemoveDecorator( string decoratorId );
	UIElement ApplyDecorators<TContext>( string componentId, UIElement inner, TContext context );
}

/// <summary>Context supplied when activating a navigable <see cref="Page"/> via <see cref="IPageActivator"/>.</summary>
public sealed record PageActivationContext(
	NavPageId? PageId,
	Type PageType,
	object? Parameter,
	IEditionServiceProvider Services );

/// <summary>Typed page activator enabling constructor-injected pages without ambient service-locator lookups.</summary>
public interface IPageActivator
{
	void RegisterPage( Type pageType, Func<IEditionServiceProvider, Page> factory, bool allowReplace = false );
	void RegisterPage<TPage>( Func<IEditionServiceProvider, TPage> factory, bool allowReplace = false ) where TPage : Page;
	bool RemovePage( Type pageType );
	bool CanActivate( Type pageType );
	Page Activate( Type pageType, PageActivationContext? context = null );
}

/// <summary>Context passed to <see cref="IInspectorTabViewProvider"/> when materializing an inspector tab body.</summary>
public sealed record InspectorTabViewContext(
	string TabId,
	EntryRow? SelectedEntry,
	bool CompactLayout,
	bool AllowMultiSelect,
	IEditionServiceProvider Services );

/// <summary>Supplies a custom WinUI/Uno body for an inspector detail tab alongside declarative tab contributions.</summary>
public interface IInspectorTabViewProvider
{
	string TabId { get; }
	UIElement CreateView( InspectorTabViewContext context );
	Task RefreshAsync( UIElement view, EntryRow? selectedEntry, CancellationToken ct = default );
	void Clear( UIElement view );
	void ApplyLayout( UIElement view, bool compactLayout )
	{
	}
}