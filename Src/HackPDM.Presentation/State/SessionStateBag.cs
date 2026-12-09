namespace HackPDM.Presentation.State;

/// <summary>Extensible session-scoped state bag allowing edition modules to attach isolated state without polluting Kernel.</summary>
public interface ISessionStateBag
{
	T GetOrCreate<T>( string key, Func<T> factory, Action<T>? onStale = null, Action<T>? onReset = null ) where T : class;
	bool TryGet<T>( string key, out T? value ) where T : class;
	void NotifyStale();
	void ClearAll();
}

public sealed class SessionStateBag : ISessionStateBag
{
	private sealed record Entry( object Value, Action<object>? OnStale, Action<object>? OnReset );

	private readonly Lock _gate = new();
	private readonly Dictionary<string, Entry> _entries = new( StringComparer.Ordinal );

	public T GetOrCreate<T>( string key, Func<T> factory, Action<T>? onStale = null, Action<T>? onReset = null ) where T : class
	{
		ArgumentException.ThrowIfNullOrEmpty( key );
		ArgumentNullException.ThrowIfNull( factory );
		lock( _gate )
		{
			if( _entries.TryGetValue( key, out Entry? existing ) && existing.Value is T typed )
				return typed;
			T created = factory();
			_entries[ key ] = new Entry(
				created,
				onStale is null ? null : o => onStale( (T)o ),
				onReset is null ? null : o => onReset( (T)o ) );
			return created;
		}
	}

	public bool TryGet<T>( string key, out T? value ) where T : class
	{
		lock( _gate )
		{
			if( _entries.TryGetValue( key, out Entry? existing ) && existing.Value is T typed )
			{
				value = typed;
				return true;
			}
			value = null;
			return false;
		}
	}

	public void NotifyStale()
	{
		Entry[] snapshot;
		lock( _gate )
			snapshot = [ .. _entries.Values ];
		foreach( Entry e in snapshot )
			e.OnStale?.Invoke( e.Value );
	}

	public void ClearAll()
	{
		Entry[] snapshot;
		lock( _gate )
			snapshot = [ .. _entries.Values ];
		foreach( Entry e in snapshot )
			e.OnReset?.Invoke( e.Value );
	}
}
