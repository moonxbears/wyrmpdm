using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Presentation.Contracts;

namespace HackPDM.Presentation.Commands;

/// <summary>Declarative descriptor for an executable UI command addressable by stable hierarchical ID.</summary>
public sealed record CommandDescriptor(
	string CommandId,
	string Title,
	Func<object?, bool> CanExecute,
	Func<object?, CancellationToken, Task> ExecuteAsync,
	string? Description = null,
	bool AllowWhileUiLocked = false );

/// <summary>Priority-ordered interceptor able to observe or veto command execution.</summary>
public interface ICommandInterceptor
{
	string InterceptorId { get; }
	int Priority { get; }
	ValueTask<bool> OnExecutingAsync( string commandId, object? parameter, CancellationToken ct );
	ValueTask OnExecutedAsync( string commandId, object? parameter, Exception? error, CancellationToken ct );
}

/// <summary>Owner-scoped mutable command registry supporting Add, Modify, Replace, Remove, and interceptors.</summary>
public interface ICommandRegistry
{
	void Add( CommandDescriptor command, ConflictPolicy policy = ConflictPolicy.ThrowOnDuplicateId );
	void Modify( string commandId, Func<CommandDescriptor, CommandDescriptor> transform, int priority = 0 );
	void Replace( string commandId, CommandDescriptor replacement, bool strictTarget = true );
	void Remove( string commandId );
	void AddInterceptor( string commandIdPattern, ICommandInterceptor interceptor );
	void RemoveInterceptor( string interceptorId );
}

/// <summary>Read-only command lookup and execution dispatcher consumed by menus, toolbars, buttons, and shortcuts.</summary>
public interface ICommandDispatcher
{
	event Action? CommandsChanged;
	bool IsRegistered( string commandId );
	CommandDescriptor? GetDescriptor( string commandId );
	IReadOnlyList<CommandDescriptor> GetAllDescriptors();
	bool CanExecute( string commandId, object? parameter = null );
	Task ExecuteAsync( string commandId, object? parameter = null, CancellationToken ct = default );
}