using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Configuration;
using HackPDM.Infrastructure;
using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.Events;
using HackPDM.UI.Contracts;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

using Windows.UI;

namespace HackPDM.UI.Kernel.Hosting;

/// <summary>
/// Centrally invalidated brush cache service replacing permanent static <see cref="IThemeState.ThemeChanged"/>
/// subscriptions in controls and converters.
/// </summary>
public sealed class ThemeBrushCache : IDisposable
{
	private static ThemeBrushCache? s_activeInstance;

	private readonly Lock _gate = new();
	private readonly Dictionary<(string Key, bool IsDark), SolidColorBrush?> _solidCache = [];
	private readonly Dictionary<string, Brush?> _customCache = new( StringComparer.Ordinal );
	private readonly IThemeController? _themeController;
	private readonly IUiConfigStore? _configStore;
	private readonly IUiEventBus? _eventBus;
	private long _generation = 1;
	private bool _disposed;

	public ThemeBrushCache(
		IThemeController? themeController = null,
		IUiConfigStore? configStore = null,
		IUiEventBus? eventBus = null )
	{
		this._themeController = themeController;
		this._configStore = configStore;
		this._eventBus = eventBus;

		if( this._themeController is not null ) {
			this._themeController.ThemeChanged += this.OnThemeChanged;
		}

		Volatile.Write( ref s_activeInstance, this );
	}

	internal static ThemeBrushCache? ActiveInstance => Volatile.Read( ref s_activeInstance );

	public long Generation => Volatile.Read( ref this._generation );

	public bool IsDarkActive => this._themeController?.IsDarkActive ?? KernelThemeBrushes.IsDarkActive();

	public bool HighContrastText => this._themeController?.HighContrastText
		?? this._configStore?.GlobalData.Display.HighContrastText
		?? false;

	public event Action? Invalidated;

	public IDisposable Subscribe( Action onInvalidated )
	{
		ArgumentNullException.ThrowIfNull( onInvalidated );
		this.Invalidated += onInvalidated;
		return DisposeAction.Create( () => this.Invalidated -= onInvalidated );
	}

	public void Invalidate( string? reason = null )
	{
		lock( this._gate ) {
			this._solidCache.Clear();
			this._customCache.Clear();
			Interlocked.Increment( ref this._generation );
		}

		StatusBrushes.InvalidateCache();
		this.Invalidated?.Invoke();

		if( this._eventBus is not null ) {
			Task publishTask = this._eventBus.PublishAsync( new ThemeResourcesInvalidatedEventPayload( reason ?? "ThemeBrushCache.Invalidate" ) );
			if( publishTask.IsCompleted ) {
				if( publishTask.IsFaulted && publishTask.Exception is { } ex ) {
					HackLogger.Warn( nameof( ThemeBrushCache ), $"Publishing theme invalidation event failed: {ex.GetBaseException().Message}", ex.GetBaseException() );
				}
			} else {
				_ = publishTask.ContinueWith(
					static t => {
						if( t.Exception is { } ex ) {
							HackLogger.Warn( nameof( ThemeBrushCache ), $"Publishing theme invalidation event failed: {ex.GetBaseException().Message}", ex.GetBaseException() );
						}
					},
					CancellationToken.None,
					TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
					TaskScheduler.Default );
			}
		}
	}

	public SolidColorBrush? TryGetSolid( string resourceKey, bool? isDark = null, FrameworkElement? fallback = null )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( resourceKey );
		bool dark = isDark ?? this.IsDarkActive;
		(string, bool) key = (resourceKey, dark);

		lock( this._gate ) {
			if( this._solidCache.TryGetValue( key, out SolidColorBrush? cached ) ) {
				return cached;
			}
		}

		SolidColorBrush? resolved = KernelThemeBrushes.TryGetSolid( resourceKey, dark, fallback );
		lock( this._gate ) {
			this._solidCache[ key ] = resolved;
		}
		return resolved;
	}

	public SolidColorBrush GetSolidOrFallback(
		string resourceKey,
		Color fallbackColor,
		bool? isDark = null,
		FrameworkElement? fallback = null )
	{
		return this.TryGetSolid( resourceKey, isDark, fallback ) ?? new SolidColorBrush( fallbackColor );
	}

	public TBrush? GetOrCreate<TBrush>( string cacheKey, Func<bool, bool, TBrush?> factory )
		where TBrush : Brush
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( cacheKey );
		ArgumentNullException.ThrowIfNull( factory );

		lock( this._gate ) {
			if( this._customCache.TryGetValue( cacheKey, out Brush? cached ) ) {
				return cached as TBrush;
			}
		}

		TBrush? created = factory( this.IsDarkActive, this.HighContrastText );
		lock( this._gate ) {
			this._customCache[ cacheKey ] = created;
		}
		return created;
	}

	public void Dispose()
	{
		if( this._disposed ) {
			return;
		}
		this._disposed = true;

		if( this._themeController is not null ) {
			this._themeController.ThemeChanged -= this.OnThemeChanged;
		}

		lock( this._gate ) {
			this._solidCache.Clear();
			this._customCache.Clear();
		}

		Interlocked.CompareExchange( ref s_activeInstance, null, this );
	}

	private void OnThemeChanged()
	{
		this.Invalidate( "IThemeController.ThemeChanged" );
	}
}