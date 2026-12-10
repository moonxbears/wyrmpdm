using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Application;
using HackPDM.Core.Services;
using HackPDM.Infrastructure;
using HackPDM.Presentation.Slots;
using HackPDM.UI.Contracts;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace HackPDM.UI.Kernel.Hosting;

/// <summary>
/// Thread-safe, owner-scoped <see cref="IPreviewRendererRegistry"/> resolving priority-ordered entry preview renderers.
/// </summary>
public sealed class PreviewRendererRegistry : IPreviewRendererRegistry
{
	private sealed record RendererEntry(
		string OwnerModuleId,
		long Sequence,
		IPreviewRenderer Renderer );

	private sealed class StoreState
	{
		public readonly Lock Gate = new();
		public readonly List<RendererEntry> Entries = [];
		public readonly HashSet<string> InactiveModules = new( StringComparer.Ordinal );
		public long NextSequence;
		public event Action? RenderersChanged;

		public void RaiseChanged()
		{
			this.RenderersChanged?.Invoke();
		}
	}

	private readonly StoreState _state;
	private readonly string _ownerModuleId;
	private readonly bool _isRoot;

	public PreviewRendererRegistry()
		: this( new StoreState(), "host", isRoot: true )
	{
	}

	private PreviewRendererRegistry( StoreState state, string ownerModuleId, bool isRoot )
	{
		this._state = state;
		this._ownerModuleId = ownerModuleId;
		this._isRoot = isRoot;
	}

	public event Action? RenderersChanged
	{
		add => this._state.RenderersChanged += value;
		remove => this._state.RenderersChanged -= value;
	}

	public IPreviewRendererRegistry CreateScoped( string ownerModuleId )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( ownerModuleId );
		return new PreviewRendererRegistry( this._state, ownerModuleId.Trim(), isRoot: false );
	}

	public void Add( IPreviewRenderer renderer, bool allowReplace = false )
	{
		ArgumentNullException.ThrowIfNull( renderer );
		string id = ContributionIdValidator.Validate( renderer.RendererId, nameof( renderer ) );

		lock( this._state.Gate ) {
			bool exists = this._state.Entries.Any( e =>
				!this._state.InactiveModules.Contains( e.OwnerModuleId )
				&& string.Equals( e.Renderer.RendererId, id, StringComparison.Ordinal ) );
			if( exists && !allowReplace ) {
				throw new InvalidOperationException( $"Preview renderer '{id}' is already registered." );
			}

			this._state.Entries.RemoveAll( e =>
				string.Equals( e.Renderer.RendererId, id, StringComparison.Ordinal )
				&& ( allowReplace || string.Equals( e.OwnerModuleId, this._ownerModuleId, StringComparison.Ordinal ) ) );
			this._state.Entries.Add( new RendererEntry( this._ownerModuleId, ++this._state.NextSequence, renderer ) );
		}

		this._state.RaiseChanged();
	}

	public bool Replace( string rendererId, IPreviewRenderer replacement )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( rendererId );
		ArgumentNullException.ThrowIfNull( replacement );
		_ = ContributionIdValidator.Validate( replacement.RendererId, nameof( replacement ) );

		lock( this._state.Gate ) {
			int idx = this._state.Entries.FindIndex( e =>
				string.Equals( e.Renderer.RendererId, rendererId, StringComparison.Ordinal ) );
			if( idx < 0 ) {
				return false;
			}
			this._state.Entries[ idx ] = new RendererEntry( this._ownerModuleId, ++this._state.NextSequence, replacement );
		}

		this._state.RaiseChanged();
		return true;
	}

	public bool Remove( string rendererId )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( rendererId );
		bool removed;
		lock( this._state.Gate ) {
			removed = this._state.Entries.RemoveAll( e =>
				string.Equals( e.Renderer.RendererId, rendererId, StringComparison.Ordinal )
				&& ( this._isRoot || string.Equals( e.OwnerModuleId, this._ownerModuleId, StringComparison.Ordinal ) ) ) > 0;
		}
		if( removed ) {
			this._state.RaiseChanged();
		}
		return removed;
	}

	public IReadOnlyList<IPreviewRenderer> GetAll()
	{
		lock( this._state.Gate ) {
			return this._state.Entries
				.Where( e => !this._state.InactiveModules.Contains( e.OwnerModuleId ) )
				.OrderBy( static e => e.Renderer.Priority )
				.ThenBy( static e => e.Sequence )
				.Select( static e => e.Renderer )
				.ToList();
		}
	}

	public IPreviewRenderer? Resolve( EntryRow entry, byte[]? previewBytes )
	{
		ArgumentNullException.ThrowIfNull( entry );
		IReadOnlyList<IPreviewRenderer> renderers = this.GetAll();
		for( int i = 0; i < renderers.Count; i++ ) {
			if( renderers[ i ].CanRender( entry, previewBytes ) ) {
				return renderers[ i ];
			}
		}
		return null;
	}

	public void SetModuleActive( string ownerModuleId, bool isActive )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( ownerModuleId );
		bool changed;
		lock( this._state.Gate ) {
			changed = isActive
				? this._state.InactiveModules.Remove( ownerModuleId )
				: this._state.InactiveModules.Add( ownerModuleId );
		}
		if( changed ) {
			this._state.RaiseChanged();
		}
	}

	public int RevokeOwner( string ownerModuleId )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( ownerModuleId );
		int removed;
		lock( this._state.Gate ) {
			this._state.InactiveModules.Remove( ownerModuleId );
			removed = this._state.Entries.RemoveAll( e => string.Equals( e.OwnerModuleId, ownerModuleId, StringComparison.Ordinal ) );
		}
		if( removed > 0 ) {
			this._state.RaiseChanged();
		}
		return removed;
	}
}

/// <summary>Built-in Kernel preview renderer decoding validated raster preview image bytes.</summary>
internal sealed class RasterImagePreviewRenderer(
	IPreviewImageLoader loader,
	IPreviewValidatorRegistry? validators = null ) : IPreviewRenderer
{
	public const string BuiltInId = "kernel.preview.rasterImage";

	private readonly IPreviewImageLoader _loader = loader ?? throw new ArgumentNullException( nameof( loader ) );
	private readonly IPreviewValidatorRegistry? _validators = validators;

	public string RendererId => BuiltInId;
	public int Priority => 100;

	public bool CanRender( EntryRow entry, byte[]? previewBytes )
	{
		if( previewBytes is not { Length: > 0 } ) {
			return false;
		}
		return this._validators is null || this._validators.Validate( previewBytes ) is null;
	}

	public async Task<UIElement> CreateViewAsync( EntryRow entry, byte[]? previewBytes, CancellationToken ct = default )
	{
		ImageSource? source = await this._loader.FromBytesAsync( previewBytes, ct );
		return new Image {
			Source = source,
			Stretch = Stretch.Uniform,
			HorizontalAlignment = HorizontalAlignment.Center,
			VerticalAlignment = VerticalAlignment.Center,
		};
	}
}

/// <summary>Built-in Kernel fallback preview renderer showing the OS file icon or registered file-type icon.</summary>
internal sealed class FileIconFallbackPreviewRenderer( IPreviewImageLoader loader ) : IPreviewRenderer
{
	public const string BuiltInId = "kernel.preview.fileIconFallback";

	private readonly IPreviewImageLoader _loader = loader ?? throw new ArgumentNullException( nameof( loader ) );

	public string RendererId => BuiltInId;
	public int Priority => 1000;

	public bool CanRender( EntryRow entry, byte[]? previewBytes )
	{
		return entry is not null;
	}

	public async Task<UIElement> CreateViewAsync( EntryRow entry, byte[]? previewBytes, CancellationToken ct = default )
	{
		string? localPath = ( (IEntryFileSource)entry ).LocalPath;
		ImageSource? source = await this._loader.FromFileIconAsync( localPath, 512, ct )
			?? EntryIcons.ForType( entry.Type );
		return new Image {
			Source = source,
			Stretch = Stretch.Uniform,
			MaxWidth = 96,
			MaxHeight = 96,
			HorizontalAlignment = HorizontalAlignment.Center,
			VerticalAlignment = VerticalAlignment.Center,
		};
	}
}