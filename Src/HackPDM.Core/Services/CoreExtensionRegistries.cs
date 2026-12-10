using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;

using HackPDM.Core.Application;
using HackPDM.Core.Primitives;

namespace HackPDM.Core.Services;

/// <summary>
/// Default <see cref="IPdmCallContextAccessor"/> backed by <see cref="AsyncLocal{T}"/>
/// with safe nested push/pop restoration across async flows.
/// </summary>
public sealed class PdmCallContextAccessor : IPdmCallContextAccessor
{
	private sealed class ContextFrame( object token, PdmCallContext context, ContextFrame? parent )
	{
		public object Token { get; } = token;
		public PdmCallContext Context { get; } = context;
		public ContextFrame? Parent { get; } = parent;
	}

	private sealed class PopScope( PdmCallContextAccessor owner, object expectedToken ) : IDisposable
	{
		private int _disposed;

		public void Dispose()
		{
			if( Interlocked.Exchange( ref this._disposed, 1 ) != 0 )
				return;

			ContextFrame? current = owner._current.Value;
			if( current is not null && ReferenceEquals( current.Token, expectedToken ) ) {
				owner._current.Value = current.Parent;
				return;
			}

			// Out-of-order dispose: preserve remaining frames and their stable identity tokens.
			owner._current.Value = RemoveFrame( current, expectedToken );
		}

		private static ContextFrame? RemoveFrame( ContextFrame? head, object targetToken )
		{
			if( head is null )
				return null;
			if( ReferenceEquals( head.Token, targetToken ) )
				return head.Parent;
			ContextFrame? nextParent = RemoveFrame( head.Parent, targetToken );
			return ReferenceEquals( nextParent, head.Parent ) ? head : new ContextFrame( head.Token, head.Context, nextParent );
		}
	}

	private readonly AsyncLocal<ContextFrame?> _current = new();
	private readonly PdmCallContext _defaultContext;

	public PdmCallContextAccessor( PdmCallContext? defaultContext = null )
	{
		this._defaultContext = defaultContext ?? CreateDesktopDefault();
	}

	public PdmCallContext Current => this._current.Value?.Context ?? this._defaultContext;

	public IDisposable Push( PdmCallContext context )
	{
		ArgumentNullException.ThrowIfNull( context );
		object token = new();
		ContextFrame next = new( token, context, this._current.Value );
		this._current.Value = next;
		return new PopScope( this, token );
	}

	private static PdmCallContext CreateDesktopDefault()
	{
		string user = string.IsNullOrWhiteSpace( Environment.UserName ) ? "local" : Environment.UserName;
		return new PdmCallContext( CallId: "desktop", CallerPrincipal: user, Transport: "desktop" );
	}
}

/// <summary>Default priority-ordered implementation of <see cref="IPdmWorkflowInterceptorRegistry"/>.</summary>
public sealed class PdmWorkflowInterceptorRegistry : IPdmWorkflowInterceptorRegistry
{
	private readonly CoreOrderedRegistry<IPdmWorkflowInterceptor> _registry = new(
		static i => i.InterceptorId,
		static i => i.Priority,
		"Workflow interceptor" );

	public void Add( IPdmWorkflowInterceptor interceptor )
	{
		this._registry.Add( interceptor );
	}

	public void Replace( string interceptorId, IPdmWorkflowInterceptor replacement )
	{
		this._registry.Replace( interceptorId, replacement );
	}

	public bool Remove( string interceptorId )
	{
		return this._registry.Remove( interceptorId );
	}

	public bool TryGet( string interceptorId, [MaybeNullWhen( false )] out IPdmWorkflowInterceptor interceptor )
	{
		return this._registry.TryGet( interceptorId, out interceptor );
	}

	public IReadOnlyList<IPdmWorkflowInterceptor> GetAll()
	{
		return this._registry.GetAll();
	}
}

/// <summary>Default priority-ordered implementation of <see cref="IPdmReadInterceptorRegistry"/>.</summary>
public sealed class PdmReadInterceptorRegistry : IPdmReadInterceptorRegistry
{
	private readonly CoreOrderedRegistry<IPdmReadInterceptor> _registry = new(
		static i => i.InterceptorId,
		static i => i.Priority,
		"Read interceptor" );

	public void Add( IPdmReadInterceptor interceptor )
	{
		this._registry.Add( interceptor );
	}

	public void Replace( string interceptorId, IPdmReadInterceptor replacement )
	{
		this._registry.Replace( interceptorId, replacement );
	}

	public bool Remove( string interceptorId )
	{
		return this._registry.Remove( interceptorId );
	}

	public bool TryGet( string interceptorId, [MaybeNullWhen( false )] out IPdmReadInterceptor interceptor )
	{
		return this._registry.TryGet( interceptorId, out interceptor );
	}

	public IReadOnlyList<IPdmReadInterceptor> GetAll()
	{
		return this._registry.GetAll();
	}
}

/// <summary>Default priority-ordered implementation of <see cref="IWatcherNoiseFilterRegistry"/>.</summary>
public sealed class WatcherNoiseFilterRegistry : IWatcherNoiseFilterRegistry
{
	public const string BuiltInNoiseFilterId = "kernel.watcher.noise";

	private readonly CoreOrderedRegistry<IWatcherNoiseFilter> _registry = new(
		static f => f.FilterId,
		static f => f.Priority,
		"Watcher noise filter" );

	public WatcherNoiseFilterRegistry( bool registerDefaults = true )
	{
		if( registerDefaults )
			this._registry.Add( BuiltInWatcherNoiseFilter.Instance );
	}

	public void Add( IWatcherNoiseFilter filter )
	{
		this._registry.Add( filter );
	}

	public void Replace( string filterId, IWatcherNoiseFilter replacement )
	{
		this._registry.Replace( filterId, replacement );
	}

	public bool Remove( string filterId )
	{
		return this._registry.Remove( filterId );
	}

	public bool TryGet( string filterId, [MaybeNullWhen( false )] out IWatcherNoiseFilter filter )
	{
		return this._registry.TryGet( filterId, out filter );
	}

	public IReadOnlyList<IWatcherNoiseFilter> GetAll()
	{
		return this._registry.GetAll();
	}

	public bool IsNoise( string fullPath )
	{
		if( string.IsNullOrWhiteSpace( fullPath ) )
			return true;

		IReadOnlyList<IWatcherNoiseFilter> filters = this._registry.GetAll();
		for( int i = 0; i < filters.Count; i++ ) {
			if( filters[ i ].IsNoise( fullPath ) )
				return true;
		}
		return false;
	}

	private sealed class BuiltInWatcherNoiseFilter : IWatcherNoiseFilter
	{
		public static BuiltInWatcherNoiseFilter Instance { get; } = new();
		public string FilterId => BuiltInNoiseFilterId;
		public int Priority => 100;

		public bool IsNoise( string fullPath )
		{
			return LocalFileWatcher.IsNoise( fullPath );
		}
	}
}

/// <summary>Default priority-ordered implementation of <see cref="IPreviewValidatorRegistry"/>.</summary>
public sealed class PreviewValidatorRegistry : IPreviewValidatorRegistry
{
	public const string BuiltInImageValidatorId = "kernel.preview.validator.images";

	private readonly CoreOrderedRegistry<IPreviewValidator> _registry = new(
		static v => v.ValidatorId,
		static v => v.Priority,
		"Preview validator" );

	public PreviewValidatorRegistry( bool registerDefaults = true )
	{
		if( registerDefaults )
			this._registry.Add( BuiltInImagePreviewValidator.Instance );
	}

	public void Add( IPreviewValidator validator )
	{
		this._registry.Add( validator );
	}

	public void Replace( string validatorId, IPreviewValidator replacement )
	{
		this._registry.Replace( validatorId, replacement );
	}

	public bool Remove( string validatorId )
	{
		return this._registry.Remove( validatorId );
	}

	public bool TryGet( string validatorId, [MaybeNullWhen( false )] out IPreviewValidator validator )
	{
		return this._registry.TryGet( validatorId, out validator );
	}

	public IReadOnlyList<IPreviewValidator> GetAll()
	{
		return this._registry.GetAll();
	}

	public string? Validate( ReadOnlySpan<byte> bytes )
	{
		IReadOnlyList<IPreviewValidator> validators = this._registry.GetAll();
		for( int i = 0; i < validators.Count; i++ ) {
			string? error = validators[ i ].Validate( bytes );
			if( error is not null )
				return error;
		}
		return null;
	}

	private sealed class BuiltInImagePreviewValidator : IPreviewValidator
	{
		public static BuiltInImagePreviewValidator Instance { get; } = new();
		public string ValidatorId => BuiltInImageValidatorId;
		public int Priority => 100;

		public string? Validate( ReadOnlySpan<byte> bytes )
		{
			return PreviewImageValidator.Validate( bytes );
		}
	}
}