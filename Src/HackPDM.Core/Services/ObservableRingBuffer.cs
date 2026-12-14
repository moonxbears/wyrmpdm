using System.Collections;
using System.Collections.Specialized;
using System.ComponentModel;

namespace HackPDM.Core.Services;

/// <summary>Fixed-capacity circular list dropping its oldest item in O(1), supporting oldest-first or newest-first binding.</summary>
public sealed class ObservableRingBuffer<T>
	: IList<T>, IReadOnlyList<T>, IList, INotifyCollectionChanged, INotifyPropertyChanged
{
	private const int InitialAllocation = 16;
	private const int ShrinkClearThreshold = 4096;
	private const int IncrementalBatchLimit = 10;

	private static readonly PropertyChangedEventArgs CountChangedArgs = new( nameof( Count ) );
	private static readonly PropertyChangedEventArgs CapacityChangedArgs = new( nameof( Capacity ) );
	private static readonly PropertyChangedEventArgs IndexerChangedArgs = new( "Item[]" );
	private static readonly NotifyCollectionChangedEventArgs ResetChangedArgs =
		new( NotifyCollectionChangedAction.Reset );

	private readonly record struct AddOutcome( bool Evicted, bool CountIncreased, T? Removed, int RemovedIndex, int AddedIndex, T AddedItem );

	private readonly Lock _gate = new();
	private readonly object _syncRoot = new();
	private T[] _buffer = [];
	private int _head;
	private int _count;
	private int _capacity;

	public int Capacity
	{
		get
		{
			lock( this._gate )
				return this._capacity;
		}
	}

	public int Count
	{
		get
		{
			lock( this._gate )
				return this._count;
		}
	}

	public bool NewestFirst { get; }
	public bool IsReadOnly => false;
	bool IList.IsFixedSize => false;
	bool ICollection.IsSynchronized => true;
	object ICollection.SyncRoot => this._syncRoot;

	public event NotifyCollectionChangedEventHandler? CollectionChanged;
	public event PropertyChangedEventHandler? PropertyChanged;

	public ObservableRingBuffer( int capacity = 10, bool newestFirst = false )
	{
		if( capacity <= 0 )
			throw new ArgumentOutOfRangeException( nameof( capacity ), "Capacity must be greater than zero." );
		_capacity = capacity;
		NewestFirst = newestFirst;
	}

	public T this[ int index ]
	{
		get
		{
			lock( this._gate )
			{
				this.ValidateIndex( index );
				return this._buffer[ this.PhysicalIndex( index ) ]!;
			}
		}
		set
		{
			T oldItem;
			lock( this._gate )
			{
				this.ValidateIndex( index );
				int physical = this.PhysicalIndex( index );
				oldItem = this._buffer[ physical ];
				this._buffer[ physical ] = value;
			}
			this.PropertyChanged?.Invoke( this, IndexerChangedArgs );
			this.CollectionChanged?.Invoke(
				this, new NotifyCollectionChangedEventArgs( NotifyCollectionChangedAction.Replace, value, oldItem, index ) );
		}
	}

	public void Add( T item ) => _ = this.AddCore( item );

	private int AddCore( T item )
	{
		T? removed = default;
		int removedIndex = -1;
		bool evicted = false;
		AddOutcome directOutcome = default;
		bool insertedDirectly = false;

		lock( this._gate )
		{
			if( this._count < this._capacity )
			{
				this.EnsureBufferFor( this._count + 1 );
				int addedIndex = this.WriteUncheckedLocked( item );
				directOutcome = new AddOutcome( false, true, default, -1, addedIndex, item );
				insertedDirectly = true;
			}
			else
			{
				evicted = true;
				removedIndex = this.NewestFirst ? this._count - 1 : 0;
				int slot = this.NewestFirst ? StepBack( this._head, this._buffer.Length ) : this._head;
				removed = this._buffer[ slot ];
				this._buffer[ slot ] = default!;
				if( !this.NewestFirst )
					this._head = StepForward( this._head, this._buffer.Length );
				this._count--;
			}
		}

		if( insertedDirectly )
		{
			this.RaiseAddNotifications( directOutcome );
			return directOutcome.AddedIndex;
		}

		if( evicted )
		{
			this.CollectionChanged?.Invoke(
				this, new NotifyCollectionChangedEventArgs( NotifyCollectionChangedAction.Remove, removed, removedIndex ) );
		}

		AddOutcome postOutcome = this.InsertAfterEviction( item );
		this.RaiseAddNotifications( postOutcome );
		return postOutcome.AddedIndex;
	}

	private AddOutcome InsertAfterEviction( T item )
	{
		while( true )
		{
			T? extraRemoved = default;
			int extraRemovedIndex = -1;
			bool needExtraEviction = false;
			lock( this._gate )
			{
				if( this._count < this._capacity )
				{
					this.EnsureBufferFor( this._count + 1 );
					int addedIndex = this.WriteUncheckedLocked( item );
					return new AddOutcome( false, false, default, -1, addedIndex, item );
				}
				needExtraEviction = true;
				extraRemovedIndex = this.NewestFirst ? this._count - 1 : 0;
				int slot = this.NewestFirst ? StepBack( this._head, this._buffer.Length ) : this._head;
				extraRemoved = this._buffer[ slot ];
				this._buffer[ slot ] = default!;
				if( !this.NewestFirst )
					this._head = StepForward( this._head, this._buffer.Length );
				this._count--;
			}
			if( needExtraEviction )
			{
				this.CollectionChanged?.Invoke(
					this, new NotifyCollectionChangedEventArgs( NotifyCollectionChangedAction.Remove, extraRemoved, extraRemovedIndex ) );
			}
		}
	}

	public void AddRange( IReadOnlyList<T> items )
	{
		ArgumentNullException.ThrowIfNull( items );
		int batchCount;
		int capacity;
		lock( this._gate )
		{
			batchCount = items.Count;
			capacity = this._capacity;
			if( batchCount == 0 )
				return;
		}

		if( batchCount <= IncrementalBatchLimit && batchCount < capacity )
		{
			for( int i = 0; i < batchCount; i++ )
				this.Add( items[ i ] );
			return;
		}

		bool reset = false;
		lock( this._gate )
		{
			batchCount = items.Count;
			if( batchCount == 0 )
				return;
			if( batchCount >= this._capacity )
			{
				this.EnsureBufferFor( this._capacity );
				int start = batchCount - this._capacity;
				for( int i = 0; i < this._capacity; i++ )
					this._buffer[ i ] = items[ this.NewestFirst ? batchCount - 1 - i : start + i ];
				this._head = 0;
				this._count = this._capacity;
			}
			else
			{
				this.EnsureBufferFor( Math.Min( this._count + batchCount, this._capacity ) );
				int len = this._buffer.Length;
				for( int i = 0; i < batchCount; i++ )
				{
					if( this._count < this._capacity )
						this.WriteUncheckedLocked( items[ i ] );
					else if( this.NewestFirst )
					{
						this._head = StepBack( this._head, len );
						this._buffer[ this._head ] = items[ i ];
					}
					else
					{
						this._buffer[ this._head ] = items[ i ];
						this._head = StepForward( this._head, len );
					}
				}
			}
			reset = true;
		}

		if( reset )
			this.NotifyReset();
	}

	public void Clear()
	{
		bool cleared = false;
		lock( this._gate )
		{
			if( this._count == 0 )
				return;
			if( this._buffer.Length > ShrinkClearThreshold )
				this._buffer = [];
			else
				Array.Clear( this._buffer, 0, this._buffer.Length );
			this._head = 0;
			this._count = 0;
			cleared = true;
		}
		if( cleared )
			this.NotifyReset();
	}

	public void Resize( int newCapacity )
	{
		if( newCapacity <= 0 )
			throw new ArgumentOutOfRangeException( nameof( newCapacity ), "Capacity must be greater than zero." );
		bool capacityChanged = false;
		bool countChanged = false;
		lock( this._gate )
		{
			if( newCapacity == this._capacity )
				return;
			int previousCount = this._count;
			if( this._count == 0 )
			{
				if( this._buffer.Length > newCapacity )
					this._buffer = [];
			}
			else if( this._count > newCapacity || this._buffer.Length > newCapacity )
			{
				int keep = Math.Min( this._count, newCapacity );
				T[] next = new T[ newCapacity ];
				this.CopyToCore( next, 0, this.NewestFirst ? 0 : this._count - keep, keep );
				this._buffer = next;
				this._head = 0;
				this._count = keep;
			}
			this._capacity = newCapacity;
			capacityChanged = true;
			countChanged = this._count != previousCount;
		}
		if( capacityChanged )
			this.PropertyChanged?.Invoke( this, CapacityChangedArgs );
		if( countChanged )
			this.NotifyReset();
	}

	public IEnumerator<T> GetEnumerator()
	{
		T[] snapshot;
		lock( _gate )
		{
			if( _count == 0 )
				return Enumerable.Empty<T>().GetEnumerator();
			snapshot = new T[ _count ];
			CopyToCore( snapshot, 0, 0, _count );
		}
		return ( (IEnumerable<T>)snapshot ).GetEnumerator();
	}

	IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

	public int IndexOf( T item )
	{
		EqualityComparer<T> comparer = EqualityComparer<T>.Default;
		lock( _gate )
		{
			for( int i = 0; i < _count; i++ )
			{
				if( comparer.Equals( _buffer[ PhysicalIndex( i ) ], item ) )
					return i;
			}
			return -1;
		}
	}

	public bool Contains( T item ) => IndexOf( item ) >= 0;

	public void CopyTo( T[] array, int arrayIndex )
	{
		ArgumentNullException.ThrowIfNull( array );
		ArgumentOutOfRangeException.ThrowIfNegative( arrayIndex );
		lock( _gate )
		{
			EnsureDestinationFits( array, arrayIndex );
			CopyToCore( array, arrayIndex, 0, _count );
		}
	}

	public bool Remove( T item )
		=> throw new NotSupportedException( "Arbitrary removes are not supported on RingBuffers." );
	public void Insert( int index, T item )
		=> throw new NotSupportedException( "Arbitrary inserts are not supported on RingBuffers." );
	public void RemoveAt( int index )
		=> throw new NotSupportedException( "Arbitrary removes are not supported on RingBuffers." );

	object? IList.this[ int index ]
	{
		get => this[ index ];
		set => this[ index ] = (T)value!;
	}

	int IList.Add( object? value ) => this.AddCore( (T)value! );

	bool IList.Contains( object? value ) => value is T item && Contains( item );
	int IList.IndexOf( object? value ) => value is T item ? IndexOf( item ) : -1;
	void IList.Insert( int index, object? value ) => Insert( index, (T)value! );
	void IList.Remove( object? value ) => Remove( default! );
	void IList.RemoveAt( int index ) => RemoveAt( index );

	void ICollection.CopyTo( Array array, int index )
	{
		ArgumentNullException.ThrowIfNull( array );
		ArgumentOutOfRangeException.ThrowIfNegative( index );
		if( array is T[] typed )
		{
			CopyTo( typed, index );
			return;
		}
		lock( _gate )
		{
			EnsureDestinationFits( array, index );
			for( int i = 0; i < _count; i++ )
				array.SetValue( _buffer[ PhysicalIndex( i ) ], index + i );
		}
	}

	private static int StepBack( int index, int length ) => index == 0 ? length - 1 : index - 1;
	private static int StepForward( int index, int length ) => index + 1 == length ? 0 : index + 1;

	private int WriteUncheckedLocked( T item )
	{
		int addedIndex;
		if( NewestFirst )
		{
			_head = StepBack( _head, _buffer.Length );
			_buffer[ _head ] = item;
			addedIndex = 0;
		}
		else
		{
			addedIndex = _count;
			_buffer[ PhysicalIndex( addedIndex ) ] = item;
		}
		_count++;
		return addedIndex;
	}

	private int PhysicalIndex( int logicalIndex )
	{
		int raw = _head + logicalIndex;
		return raw >= _buffer.Length ? raw - _buffer.Length : raw;
	}

	private void EnsureBufferFor( int needed )
	{
		int target = Math.Min( needed, _capacity );
		if( _buffer.Length >= target )
			return;
		int grown = _buffer.Length == 0
			? InitialAllocation
			: ( _buffer.Length > _capacity / 2 ? _capacity : _buffer.Length * 2 );
		T[] next = new T[ Math.Clamp( grown, target, _capacity ) ];
		if( _count > 0 )
			CopyToCore( next, 0, 0, _count );
		_buffer = next;
		_head = 0;
	}

	private void CopyToCore( T[] destination, int destIndex, int logicalStart, int length )
	{
		if( length <= 0 )
			return;
		int start = PhysicalIndex( logicalStart );
		int first = Math.Min( length, _buffer.Length - start );
		Array.Copy( _buffer, start, destination, destIndex, first );
		if( length > first )
			Array.Copy( _buffer, 0, destination, destIndex + first, length - first );
	}

	private void ValidateIndex( int index )
	{
		if( (uint)index >= (uint)_count )
			throw new ArgumentOutOfRangeException( nameof( index ), "Index was out of range." );
	}

	private void EnsureDestinationFits( Array array, int index )
	{
		if( array.Length - index < _count )
			throw new ArgumentException( "Destination array is not long enough to copy all items.", nameof( array ) );
	}

	private void RaiseAddNotifications( AddOutcome outcome )
	{
		if( outcome.Evicted )
		{
			this.CollectionChanged?.Invoke(
				this, new NotifyCollectionChangedEventArgs( NotifyCollectionChangedAction.Remove, outcome.Removed, outcome.RemovedIndex ) );
		}
		else if( outcome.CountIncreased )
		{
			this.PropertyChanged?.Invoke( this, CountChangedArgs );
		}
		this.PropertyChanged?.Invoke( this, IndexerChangedArgs );
		this.CollectionChanged?.Invoke(
			this, new NotifyCollectionChangedEventArgs( NotifyCollectionChangedAction.Add, outcome.AddedItem, outcome.AddedIndex ) );
	}

	private void NotifyReset()
	{
		this.PropertyChanged?.Invoke( this, CountChangedArgs );
		this.PropertyChanged?.Invoke( this, IndexerChangedArgs );
		this.CollectionChanged?.Invoke( this, ResetChangedArgs );
	}
}