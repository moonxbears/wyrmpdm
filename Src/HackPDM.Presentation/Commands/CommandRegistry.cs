using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.Pipelines;
using HackPDM.Presentation.Slots;

namespace HackPDM.Presentation.Commands;

/// <summary>
/// Pure-C# owner-tagged command registry and interceptor-aware dispatcher backed by a reversible mutation ledger.
/// </summary>
public sealed class CommandRegistry : ICommandRegistry, ICommandDispatcher
{
	private sealed record InterceptorEntry(
		string OwnerModuleId,
		long Sequence,
		string Pattern,
		ICommandInterceptor Interceptor );

	private sealed class InterceptorStore
	{
		public readonly Lock Gate = new();
		public readonly List<InterceptorEntry> Entries = [];
		public readonly HashSet<string> InactiveModules = new( StringComparer.Ordinal );
		public long NextSequence;
	}

	private readonly OrderedContributionLedger<CommandDescriptor> _commands;
	private readonly InterceptorStore _interceptors;
	private readonly string _ownerModuleId;
	private readonly bool _isRoot;

	public CommandRegistry()
		: this(
			new OrderedContributionLedger<CommandDescriptor>( static c => c.CommandId, static _ => 0, lowerPriorityRunsFirst: false ),
			new InterceptorStore(),
			"host",
			isRoot: true )
	{
	}

	private CommandRegistry(
		OrderedContributionLedger<CommandDescriptor> commands,
		InterceptorStore interceptors,
		string ownerModuleId,
		bool isRoot )
	{
		this._commands = commands;
		this._interceptors = interceptors;
		this._ownerModuleId = ownerModuleId;
		this._isRoot = isRoot;
	}

	public event Action? CommandsChanged
	{
		add => this._commands.Changed += value;
		remove => this._commands.Changed -= value;
	}

	public ICommandRegistry CreateScopedRegistry( string ownerModuleId )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( ownerModuleId );
		return new CommandRegistry( this._commands, this._interceptors, ownerModuleId.Trim(), isRoot: false );
	}

	public void Add( CommandDescriptor command, ConflictPolicy policy = ConflictPolicy.ThrowOnDuplicateId )
	{
		ValidateCommand( command );
		this._commands.Add( this._ownerModuleId, command, policy );
	}

	public void Modify( string commandId, Func<CommandDescriptor, CommandDescriptor> transform, int priority = 0 )
	{
		this._commands.Modify( this._ownerModuleId, commandId, transform, priority );
	}

	public void Replace( string commandId, CommandDescriptor replacement, bool strictTarget = true )
	{
		ValidateCommand( replacement );
		this._commands.Replace( this._ownerModuleId, commandId, replacement, strictTarget );
	}

	public void Remove( string commandId )
	{
		this._commands.Remove( this._ownerModuleId, commandId );
	}

	public void AddInterceptor( string commandIdPattern, ICommandInterceptor interceptor )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( commandIdPattern );
		ArgumentNullException.ThrowIfNull( interceptor );
		string interceptorId = ContributionIdValidator.Validate( interceptor.InterceptorId, nameof( interceptor ) );

		lock( this._interceptors.Gate ) {
			if( this._interceptors.Entries.Any( e => string.Equals( e.Interceptor.InterceptorId, interceptorId, StringComparison.Ordinal ) ) )
				throw new InvalidOperationException( $"Command interceptor '{interceptorId}' is already registered." );
			this._interceptors.Entries.Add( new InterceptorEntry(
				this._ownerModuleId, ++this._interceptors.NextSequence, commandIdPattern.Trim(), interceptor ) );
		}
	}

	public void RemoveInterceptor( string interceptorId )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( interceptorId );
		lock( this._interceptors.Gate ) {
			this._interceptors.Entries.RemoveAll( e =>
				string.Equals( e.Interceptor.InterceptorId, interceptorId, StringComparison.Ordinal )
				&& ( this._isRoot || string.Equals( e.OwnerModuleId, this._ownerModuleId, StringComparison.Ordinal ) ) );
		}
	}

	public void SetModuleActive( string ownerModuleId, bool isActive )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( ownerModuleId );
		lock( this._interceptors.Gate ) {
			if( isActive )
				this._interceptors.InactiveModules.Remove( ownerModuleId );
			else
				this._interceptors.InactiveModules.Add( ownerModuleId );
		}
		this._commands.SetModuleActive( ownerModuleId, isActive );
	}

	public int RevokeOwner( string ownerModuleId )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( ownerModuleId );
		int removed;
		lock( this._interceptors.Gate ) {
			this._interceptors.InactiveModules.Remove( ownerModuleId );
			removed = this._interceptors.Entries.RemoveAll( e => string.Equals( e.OwnerModuleId, ownerModuleId, StringComparison.Ordinal ) );
		}
		return removed + this._commands.RevokeOwner( ownerModuleId );
	}

	public bool IsRegistered( string commandId )
	{
		return this._commands.ContainsId( commandId );
	}

	public CommandDescriptor? GetDescriptor( string commandId )
	{
		return this._commands.TryGetById( commandId, out CommandDescriptor? descriptor ) ? descriptor : null;
	}

	public IReadOnlyList<CommandDescriptor> GetAllDescriptors()
	{
		return this._commands.GetOrdered();
	}

	public bool CanExecute( string commandId, object? parameter = null )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( commandId );
		CommandDescriptor? descriptor = this.GetDescriptor( commandId );
		return descriptor is not null && descriptor.CanExecute( parameter );
	}

	public async Task ExecuteAsync( string commandId, object? parameter = null, CancellationToken ct = default )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( commandId );
		CommandDescriptor descriptor = this.GetDescriptor( commandId )
			?? throw new InvalidOperationException( $"Command '{commandId}' is not registered." );
		if( !descriptor.CanExecute( parameter ) )
			return;

		List<ICommandInterceptor> matchingInterceptors = this.GetMatchingInterceptors( commandId );
		List<ICommandInterceptor> entered = new( matchingInterceptors.Count );
		bool vetoed = false;
		Exception? failure = null;
		try {
			for( int i = 0; i < matchingInterceptors.Count; i++ ) {
				ICommandInterceptor interceptor = matchingInterceptors[ i ];
				if( !await interceptor.OnExecutingAsync( commandId, parameter, ct ).ConfigureAwait( false ) ) {
					vetoed = true;
					return;
				}
				entered.Add( interceptor );
			}

			await descriptor.ExecuteAsync( parameter, ct ).ConfigureAwait( false );
		} catch( Exception ex ) {
			failure = ex;
			throw;
		} finally {
			if( !vetoed && entered.Count > 0 ) {
				List<Exception>? cleanupErrors = null;
				for( int i = entered.Count - 1; i >= 0; i-- ) {
					try {
						await entered[ i ].OnExecutedAsync( commandId, parameter, failure, ct ).ConfigureAwait( false );
					} catch( Exception ex ) {
						cleanupErrors ??= [];
						cleanupErrors.Add( ex );
					}
				}

				if( cleanupErrors is { Count: > 0 } ) {
					if( failure is not null ) {
						throw new AggregateException( [ failure, .. cleanupErrors ] );
					}
					if( cleanupErrors.Count == 1 ) {
						ExceptionDispatchInfo.Capture( cleanupErrors[ 0 ] ).Throw();
					}
					throw new AggregateException( cleanupErrors );
				}
			}
		}
	}

	private List<ICommandInterceptor> GetMatchingInterceptors( string commandId )
	{
		lock( this._interceptors.Gate ) {
			return this._interceptors.Entries
				.Where( e => !this._interceptors.InactiveModules.Contains( e.OwnerModuleId ) && MatchesPattern( e.Pattern, commandId ) )
				.OrderBy( static e => e.Interceptor.Priority )
				.ThenBy( static e => e.Sequence )
				.Select( static e => e.Interceptor )
				.ToList();
		}
	}

	private static void ValidateCommand( CommandDescriptor command )
	{
		ArgumentNullException.ThrowIfNull( command );
		ArgumentNullException.ThrowIfNull( command.CanExecute );
		ArgumentNullException.ThrowIfNull( command.ExecuteAsync );
	}

	private static bool MatchesPattern( string pattern, string commandId )
	{
		if( string.Equals( pattern, "*", StringComparison.Ordinal ) )
			return true;
		if( pattern.EndsWith( '*' ) )
			return commandId.StartsWith( pattern[ ..^1 ], StringComparison.Ordinal );
		return string.Equals( pattern, commandId, StringComparison.Ordinal );
	}
}