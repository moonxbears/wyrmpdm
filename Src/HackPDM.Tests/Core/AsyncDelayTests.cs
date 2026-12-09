using System.Diagnostics;

namespace HackPDM.Tests.Core;

public sealed class AsyncDelayTests
{
	[Fact]
	public async Task WaitAsync_ReturnsTrue_WhenDelayElapses()
	{
		using CancellationTokenSource cts = new();
		Task<bool> waitTask = AsyncDelay.WaitAsync( 15, cts.Token );

		bool elapsed = await waitTask;

		Assert.True( elapsed );
		Assert.Equal( TaskStatus.RanToCompletion, waitTask.Status );
	}

	[Fact]
	public async Task WaitAsync_ReturnsFalseSynchronously_WhenAlreadyCanceled()
	{
		using CancellationTokenSource cts = new();
		cts.Cancel();

		Task<bool> waitTask = AsyncDelay.WaitAsync( 5_000, cts.Token );

		Assert.True( waitTask.IsCompletedSuccessfully );
		Assert.False( await waitTask );
	}

	[Fact]
	public async Task WaitAsync_ReturnsTrueSynchronously_WhenDelayIsNonPositive()
	{
		using CancellationTokenSource cts = new();

		Task<bool> zero = AsyncDelay.WaitAsync( 0, cts.Token );
		Task<bool> negative = AsyncDelay.WaitAsync( -10, cts.Token );

		Assert.True( zero.IsCompletedSuccessfully );
		Assert.True( negative.IsCompletedSuccessfully );
		Assert.True( await zero );
		Assert.True( await negative );
	}

	[Fact]
	public async Task WaitAsync_ReturnsFalseWithoutThrowing_WhenCanceledMidWait()
	{
		using CancellationTokenSource cts = new();
		Stopwatch sw = Stopwatch.StartNew();
		Task<bool> waitTask = AsyncDelay.WaitAsync( 10_000, cts.Token );

		await Task.Delay( 20 );
		cts.Cancel();

		bool elapsed = await waitTask;
		sw.Stop();

		Assert.False( elapsed );
		Assert.Equal( TaskStatus.RanToCompletion, waitTask.Status );
		Assert.True( sw.ElapsedMilliseconds < 2_000, $"Expected fast cancellation, took {sw.ElapsedMilliseconds}ms." );
	}

	[Fact]
	public async Task WaitAsync_ConcurrentCancelAndTimerRace_CompletesCleanlyWithoutFaults()
	{
		for( int i = 0; i < 100; i++ )
		{
			using CancellationTokenSource cts = new();
			Task<bool> waitTask = AsyncDelay.WaitAsync( 1, cts.Token );
			Task cancelTask = Task.Run( () => cts.Cancel() );

			await Task.WhenAll( waitTask, cancelTask );

			Assert.Equal( TaskStatus.RanToCompletion, waitTask.Status );
		}
	}
}
