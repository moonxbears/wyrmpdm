using System;
using System.Collections.Generic;
using System.Threading;

using HackPDM.Presentation.Contracts;

using Microsoft.UI.Xaml.Controls;

namespace HackPDM.UI.Kernel.Hosting;

/// <summary>Renders typed <see cref="MenuActionContribution{TContext}"/> items into WinUI <see cref="MenuFlyout"/> containers.</summary>
public static class UiSlotHost
{
	public static void AttachMenu<TContext>(
		MenuFlyout flyout,
		string slotKey,
		Func<TContext> createContext,
		CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( flyout );
		ArgumentException.ThrowIfNullOrEmpty( slotKey );
		ArgumentNullException.ThrowIfNull( createContext );

		IReadOnlyList<MenuActionContribution<TContext>> contributions =
			HackAppHost.Services.Slots.Get<MenuActionContribution<TContext>>( slotKey );
		if( contributions.Count == 0 )
			return;

		List<(MenuActionContribution<TContext> Spec, MenuFlyoutItem Item)> items = new( contributions.Count );
		foreach( MenuActionContribution<TContext> spec in contributions )
		{
			if( spec.SeparatorBefore && flyout.Items.Count > 0 )
				flyout.Items.Add( new MenuFlyoutSeparator() );

			MenuFlyoutItem item = new()
			{
				Text = spec.Label,
				Icon = string.IsNullOrEmpty( spec.Glyph ) ? null : new FontIcon { Glyph = spec.Glyph },
			};
			MenuActionContribution<TContext> captured = spec;
			item.Click += async ( _, _ ) =>
			{
				TContext ctx = createContext();
				if( captured.CanExecute( ctx ) )
					await captured.ExecuteAsync( ctx, ct );
			};
			flyout.Items.Add( item );
			items.Add( ( captured, item ) );
		}

		flyout.Opening += ( _, _ ) =>
		{
			TContext ctx = createContext();
			foreach( var (spec, item) in items )
				item.IsEnabled = spec.CanExecute( ctx );
		};
	}
}
