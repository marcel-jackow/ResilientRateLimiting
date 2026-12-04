using Microsoft.Extensions.Time.Testing;
using System.Threading.RateLimiting;
using Xunit;

namespace ResilientRateLimiting.Tests;

public class RecoveryThresholdTests
{
    /// <summary>Larger than any local counter here holds, so in recovery the gate refuses it without calling the store, and outside recovery the store grants it while the local charge is refused and changes nothing.</summary>
    private const int Probe = 1_000;

    private static readonly TimeSpan RecoveryTime = TimeSpan.FromSeconds(10);

    private static ResilientRateLimiterOptions Options(int n) => new()
    {
        FallbackRecoveryTime = RecoveryTime,
        FallbackPermitsBeforeRecovery = n,
    };

    /// <summary>The breaker never opens here, so each failure is a real store failure.</summary>
    private static StoreHealthOptions StoreOptions() => new()
    {
        FailuresBeforeOpen = 1_000,
        BreakDuration = TimeSpan.FromSeconds(5),
        BreakerSamplingDuration = TimeSpan.FromSeconds(10),
    };

    private static LeaseSource SourceOf(RateLimitLease lease)
    {
        Assert.True(lease.TryGetMetadata(ResilientRateLimitLease.SourceMetadata, out var source));
        return Assert.IsType<LeaseSource>(source);
    }

    private static async Task<bool> InRecovery(ResilientRateLimiter limiter, FakeRateLimiter primary)
    {
        var attemptsBefore = primary.AcquireAttempts;
        using var probe = await limiter.AcquireAsync(Probe, TestContext.Current.CancellationToken);

        if (SourceOf(probe) == LeaseSource.Recovery)
        {
            Assert.Equal(attemptsBefore, primary.AcquireAttempts);
            return true;
        }

        Assert.Equal(LeaseSource.Distributed, SourceOf(probe));
        Assert.Equal(attemptsBefore + 1, primary.AcquireAttempts);
        return false;
    }

    private static async Task AllowedFallback(ResilientRateLimiter limiter, FakeRateLimiter primary, int permitCount = 1)
    {
        primary.FailTimes(1, new InvalidDataException("blip"));
        using var lease = await limiter.AcquireAsync(permitCount, TestContext.Current.CancellationToken);

        Assert.True(lease.IsAcquired);
        Assert.Equal(LeaseSource.LocalFallback, SourceOf(lease));
    }

    private static async Task StoreAnswer(ResilientRateLimiter limiter)
    {
        using var lease = await limiter.AcquireAsync(1, TestContext.Current.CancellationToken);

        Assert.True(lease.IsAcquired);
        Assert.Equal(LeaseSource.Distributed, SourceOf(lease));
    }

    [Fact]
    public async Task One_let_through_permit_does_not_start_recovery_with_the_default()
    {
        var clock = new FakeTimeProvider();
        var options = new ResilientRateLimiterOptions { FallbackRecoveryTime = RecoveryTime };
        using var primary = new FakeRateLimiter();
        using var fallback = new FakeRateLimiter(permitLimit: 100);
        using var limiter = new ResilientRateLimiter(primary, fallback, options, new StoreHealth(StoreOptions(), clock), clock);

        await AllowedFallback(limiter, primary);
        await StoreAnswer(limiter);

        Assert.False(await InRecovery(limiter, primary));
    }

    [Fact]
    public async Task N_let_through_permits_within_the_recovery_time_start_recovery()
    {
        var clock = new FakeTimeProvider();
        using var primary = new FakeRateLimiter();
        using var fallback = new FakeRateLimiter(permitLimit: 100);
        using var limiter = new ResilientRateLimiter(primary, fallback, Options(2), new StoreHealth(StoreOptions(), clock), clock);

        await AllowedFallback(limiter, primary);
        await AllowedFallback(limiter, primary);
        await StoreAnswer(limiter);

        Assert.True(await InRecovery(limiter, primary));
    }

    [Fact]
    public async Task A_store_answer_between_failures_does_not_reset_the_count()
    {
        var clock = new FakeTimeProvider();
        using var primary = new FakeRateLimiter();
        using var fallback = new FakeRateLimiter(permitLimit: 100);
        using var limiter = new ResilientRateLimiter(primary, fallback, Options(2), new StoreHealth(StoreOptions(), clock), clock);

        await AllowedFallback(limiter, primary);
        clock.Advance(TimeSpan.FromSeconds(1));
        await StoreAnswer(limiter);

        Assert.False(await InRecovery(limiter, primary));

        clock.Advance(TimeSpan.FromSeconds(1));
        await AllowedFallback(limiter, primary);
        clock.Advance(TimeSpan.FromSeconds(1));
        await StoreAnswer(limiter);

        Assert.True(await InRecovery(limiter, primary));
    }

    [Fact]
    public async Task Permits_older_than_the_recovery_time_do_not_count()
    {
        var clock = new FakeTimeProvider();
        using var primary = new FakeRateLimiter();
        using var fallback = new FakeRateLimiter(permitLimit: 100);
        using var limiter = new ResilientRateLimiter(primary, fallback, Options(2), new StoreHealth(StoreOptions(), clock), clock);

        await AllowedFallback(limiter, primary);
        clock.Advance(TimeSpan.FromSeconds(1));
        await StoreAnswer(limiter);

        clock.Advance(TimeSpan.FromSeconds(14));
        await AllowedFallback(limiter, primary);
        clock.Advance(TimeSpan.FromSeconds(1));
        await StoreAnswer(limiter);

        Assert.False(await InRecovery(limiter, primary));
    }

    [Fact]
    public async Task A_permit_exactly_one_recovery_time_old_does_not_count()
    {
        var clock = new FakeTimeProvider();
        using var primary = new FakeRateLimiter();
        using var fallback = new FakeRateLimiter(permitLimit: 100);
        using var limiter = new ResilientRateLimiter(primary, fallback, Options(2), new StoreHealth(StoreOptions(), clock), clock);

        await AllowedFallback(limiter, primary);
        clock.Advance(TimeSpan.FromSeconds(5));
        await AllowedFallback(limiter, primary);
        clock.Advance(TimeSpan.FromSeconds(5));
        await StoreAnswer(limiter);

        Assert.False(await InRecovery(limiter, primary));
    }

    [Fact]
    public async Task A_permit_one_tick_younger_than_the_recovery_time_counts()
    {
        var clock = new FakeTimeProvider();
        using var primary = new FakeRateLimiter();
        using var fallback = new FakeRateLimiter(permitLimit: 100);
        using var limiter = new ResilientRateLimiter(primary, fallback, Options(2), new StoreHealth(StoreOptions(), clock), clock);

        await AllowedFallback(limiter, primary);
        clock.Advance(TimeSpan.FromSeconds(5));
        await AllowedFallback(limiter, primary);
        clock.Advance(TimeSpan.FromSeconds(5) - TimeSpan.FromTicks(1));
        await StoreAnswer(limiter);

        Assert.True(await InRecovery(limiter, primary));
    }

    [Fact]
    public async Task Fallback_requests_the_local_counter_rejects_are_not_counted()
    {
        var clock = new FakeTimeProvider();
        using var primary = new FakeRateLimiter();
        using var fallback = new FakeRateLimiter(permitLimit: 0);
        using var limiter = new ResilientRateLimiter(primary, fallback, Options(1), new StoreHealth(StoreOptions(), clock), clock);
        var cancellationToken = TestContext.Current.CancellationToken;

        primary.FailTimes(3, new InvalidDataException("blip"));

        for (var i = 0; i < 3; i++)
        {
            using var rejected = await limiter.AcquireAsync(1, cancellationToken);
            Assert.False(rejected.IsAcquired);
            Assert.Equal(LeaseSource.LocalFallback, SourceOf(rejected));
        }

        await StoreAnswer(limiter);

        Assert.False(await InRecovery(limiter, primary));
    }

    [Fact]
    public async Task A_request_with_permit_count_N_starts_recovery_on_its_own()
    {
        var clock = new FakeTimeProvider();
        using var primary = new FakeRateLimiter();
        using var fallback = new FakeRateLimiter(permitLimit: 100);
        using var limiter = new ResilientRateLimiter(primary, fallback, Options(3), new StoreHealth(StoreOptions(), clock), clock);

        await AllowedFallback(limiter, primary, permitCount: 3);
        await StoreAnswer(limiter);

        Assert.True(await InRecovery(limiter, primary));
    }

    [Fact]
    public async Task A_recovery_gate_grant_whose_store_call_fails_is_counted()
    {
        var clock = new FakeTimeProvider();
        using var primary = new FakeRateLimiter();
        using var fallback = new FakeRateLimiter(permitLimit: 100);
        using var limiter = new ResilientRateLimiter(primary, fallback, Options(2), new StoreHealth(StoreOptions(), clock), clock);

        await AllowedFallback(limiter, primary);
        await AllowedFallback(limiter, primary);
        clock.Advance(TimeSpan.FromSeconds(1));
        await StoreAnswer(limiter);

        // In recovery every request passes the gate first, so both fallbacks below are gate grants whose store call failed.
        clock.Advance(TimeSpan.FromSeconds(1));
        await AllowedFallback(limiter, primary);
        Assert.Equal(96, fallback.AvailablePermits);

        clock.Advance(TimeSpan.FromSeconds(1));
        await AllowedFallback(limiter, primary);
        clock.Advance(TimeSpan.FromSeconds(2));
        await StoreAnswer(limiter);

        // Armed at 1 s, armed again at 5 s.
        clock.Advance(TimeSpan.FromSeconds(6));
        Assert.True(await InRecovery(limiter, primary));

        clock.Advance(TimeSpan.FromSeconds(4));
        Assert.False(await InRecovery(limiter, primary));
    }

    [Fact]
    public async Task Fallbacks_during_recovery_start_it_again()
    {
        var clock = new FakeTimeProvider();
        using var primary = new FakeRateLimiter();
        using var fallback = new FakeRateLimiter(permitLimit: 100);
        using var limiter = new ResilientRateLimiter(primary, fallback, Options(2), new StoreHealth(StoreOptions(), clock), clock);

        await AllowedFallback(limiter, primary);
        await AllowedFallback(limiter, primary);
        await StoreAnswer(limiter);

        clock.Advance(TimeSpan.FromSeconds(4));
        await AllowedFallback(limiter, primary);
        await AllowedFallback(limiter, primary);
        clock.Advance(TimeSpan.FromSeconds(1));
        await StoreAnswer(limiter);

        clock.Advance(TimeSpan.FromSeconds(7));
        Assert.True(await InRecovery(limiter, primary));

        clock.Advance(TimeSpan.FromSeconds(3));
        Assert.False(await InRecovery(limiter, primary));
    }

    [Fact]
    public async Task A_fallback_in_flight_when_recovery_starts_does_not_start_it_again()
    {
        var clock = new FakeTimeProvider();
        using var primary = new FakeRateLimiter();
        using var fallback = new FakeRateLimiter(permitLimit: 100);
        using var limiter = new ResilientRateLimiter(primary, fallback, Options(2), new StoreHealth(StoreOptions(), clock), clock);
        var cancellationToken = TestContext.Current.CancellationToken;

        await AllowedFallback(limiter, primary);
        await AllowedFallback(limiter, primary);

        // The third request enters the fallback at 1 s and hangs there.
        clock.Advance(TimeSpan.FromSeconds(1));
        fallback.HangUntilReleased();
        primary.FailTimes(1, new InvalidDataException("blip"));
        var inFlight = limiter.AcquireAsync(1, cancellationToken).AsTask();

        while (fallback.AcquireAttempts < 3)
        {
            await Task.Delay(1, cancellationToken);
        }

        // Recovery starts at 2 s; the hung request then completes as an allowed fallback.
        clock.Advance(TimeSpan.FromSeconds(1));
        await StoreAnswer(limiter);

        fallback.Release();

        using (var late = await inFlight)
        {
            Assert.True(late.IsAcquired);
            Assert.Equal(LeaseSource.LocalFallback, SourceOf(late));
        }

        clock.Advance(TimeSpan.FromSeconds(1));
        await AllowedFallback(limiter, primary);
        clock.Advance(TimeSpan.FromSeconds(1));
        await StoreAnswer(limiter);

        clock.Advance(TimeSpan.FromSeconds(8) - TimeSpan.FromTicks(1));
        Assert.True(await InRecovery(limiter, primary));

        clock.Advance(TimeSpan.FromTicks(1));
        Assert.False(await InRecovery(limiter, primary));
    }

    [Fact]
    public async Task Separate_limiters_count_separately()
    {
        var clock = new FakeTimeProvider();
        var storeHealth = new StoreHealth(StoreOptions(), clock);
        using var firstPrimary = new FakeRateLimiter();
        using var secondPrimary = new FakeRateLimiter();
        using var first = new ResilientRateLimiter(firstPrimary, new FakeRateLimiter(permitLimit: 100), Options(2), storeHealth, clock);
        using var second = new ResilientRateLimiter(secondPrimary, new FakeRateLimiter(permitLimit: 100), Options(2), storeHealth, clock);

        await AllowedFallback(first, firstPrimary);
        await AllowedFallback(second, secondPrimary);
        await StoreAnswer(first);
        await StoreAnswer(second);

        Assert.False(await InRecovery(first, firstPrimary));
        Assert.False(await InRecovery(second, secondPrimary));
    }

    [Fact]
    public async Task A_huge_N_arms_only_once_the_sum_passes_int_MaxValue()
    {
        const int Half = int.MaxValue / 2;
        var clock = new FakeTimeProvider();
        using var primary = new FakeRateLimiter();
        using var fallback = new OpenOrShutLimiter();
        using var limiter = new ResilientRateLimiter(primary, fallback, Options(int.MaxValue), new StoreHealth(StoreOptions(), clock), clock);

        await AllowedFallback(limiter, primary, permitCount: Half);
        await AllowedFallback(limiter, primary, permitCount: Half);
        await StoreAnswer(limiter);

        fallback.Open = false;
        Assert.False(await InRecovery(limiter, primary));
        fallback.Open = true;

        // The sum passes int.MaxValue here.
        await AllowedFallback(limiter, primary, permitCount: Half);
        await StoreAnswer(limiter);

        fallback.Open = false;
        Assert.True(await InRecovery(limiter, primary));
    }

    [Fact]
    public async Task Concurrent_store_answers_after_one_outage_arm_one_window()
    {
        var clock = new FakeTimeProvider();
        using var primary = new FakeRateLimiter().AlwaysFail(new InvalidDataException("down"));
        using var fallback = new FakeRateLimiter(permitLimit: 100);
        using var limiter = new ResilientRateLimiter(primary, fallback, Options(2), new StoreHealth(StoreOptions(), clock), clock);
        var cancellationToken = TestContext.Current.CancellationToken;

        var fallbacks = await Task.WhenAll(Enumerable.Range(0, 50)
            .Select(_ => Task.Run(async () => await limiter.AcquireAsync(1, cancellationToken), cancellationToken)));

        foreach (var lease in fallbacks)
        {
            Assert.True(lease.IsAcquired);
            Assert.Equal(LeaseSource.LocalFallback, SourceOf(lease));
            lease.Dispose();
        }

        primary.FailTimes(0);
        clock.Advance(TimeSpan.FromSeconds(1));

        var answers = await Task.WhenAll(Enumerable.Range(0, 20)
            .Select(_ => Task.Run(async () => await limiter.AcquireAsync(1, cancellationToken), cancellationToken)));

        foreach (var lease in answers)
        {
            Assert.True(lease.IsAcquired);
            Assert.Equal(LeaseSource.Distributed, SourceOf(lease));
            lease.Dispose();
        }

        // A later answer inside the window finds nothing left to count.
        clock.Advance(TimeSpan.FromSeconds(4));
        await StoreAnswer(limiter);

        clock.Advance(TimeSpan.FromSeconds(6) - TimeSpan.FromTicks(1));
        Assert.True(await InRecovery(limiter, primary));

        clock.Advance(TimeSpan.FromTicks(1));
        Assert.False(await InRecovery(limiter, primary));
    }

    [Fact]
    public async Task A_slow_fallback_counts_from_when_it_was_allowed()
    {
        var clock = new FakeTimeProvider();
        using var primary = new FakeRateLimiter();
        using var fallback = new OpenOrShutLimiter();
        using var limiter = new ResilientRateLimiter(primary, fallback, Options(2), new StoreHealth(StoreOptions(), clock), clock);
        var cancellationToken = TestContext.Current.CancellationToken;

        // The slow request enters the fallback at 0 s and hangs there.
        var hang = fallback.HangNextCall();
        primary.FailTimes(1, new InvalidDataException("blip"));
        var slow = limiter.AcquireAsync(1, cancellationToken).AsTask();

        while (fallback.Calls < 1)
        {
            await Task.Delay(1, cancellationToken);
        }

        // Allowed at 5 s.
        clock.Advance(TimeSpan.FromSeconds(5));
        hang.SetResult();

        using (var late = await slow)
        {
            Assert.True(late.IsAcquired);
            Assert.Equal(LeaseSource.LocalFallback, SourceOf(late));
        }

        // At 11 s its entry time is older than one recovery time, but the permit it let through is not.
        clock.Advance(TimeSpan.FromSeconds(6));
        await AllowedFallback(limiter, primary);

        clock.Advance(TimeSpan.FromSeconds(1));
        await StoreAnswer(limiter);

        fallback.Open = false;
        Assert.True(await InRecovery(limiter, primary));
    }

    [Fact]
    public async Task A_fallback_allowed_after_one_recovery_time_of_waiting_still_counts()
    {
        var clock = new FakeTimeProvider();
        using var primary = new FakeRateLimiter();
        using var fallback = new OpenOrShutLimiter();
        using var limiter = new ResilientRateLimiter(primary, fallback, Options(2), new StoreHealth(StoreOptions(), clock), clock);
        var cancellationToken = TestContext.Current.CancellationToken;

        var hang = fallback.HangNextCall();
        primary.FailTimes(1, new InvalidDataException("blip"));
        var slow = limiter.AcquireAsync(1, cancellationToken).AsTask();

        while (fallback.Calls < 1)
        {
            await Task.Delay(1, cancellationToken);
        }

        // Entered at 0 s, allowed at 12 s: waited longer than one recovery time.
        clock.Advance(TimeSpan.FromSeconds(12));
        hang.SetResult();

        using (var late = await slow)
        {
            Assert.True(late.IsAcquired);
        }

        clock.Advance(TimeSpan.FromSeconds(1));
        await AllowedFallback(limiter, primary);

        clock.Advance(TimeSpan.FromSeconds(1));
        await StoreAnswer(limiter);

        fallback.Open = false;
        Assert.True(await InRecovery(limiter, primary));
    }

    /// <summary>Grants any permit count while open and refuses every one while shut, so permit sums can pass <see cref="int.MaxValue"/>. Can hold one call until the test releases it.</summary>
    private sealed class OpenOrShutLimiter : RateLimiter
    {
        private volatile bool _open = true;
        private TaskCompletionSource? _nextCallHang;
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public TaskCompletionSource HangNextCall()
        {
            var hang = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _nextCallHang, hang);
            return hang;
        }

        public bool Open
        {
            get => _open;
            set => _open = value;
        }

        public override TimeSpan? IdleDuration => null;

        public override RateLimiterStatistics? GetStatistics() => null;

        protected override RateLimitLease AttemptAcquireCore(int permitCount) => new Lease(_open);

        protected override async ValueTask<RateLimitLease> AcquireAsyncCore(int permitCount, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);

            if (Interlocked.Exchange(ref _nextCallHang, null) is { } hang)
            {
                await hang.Task.WaitAsync(cancellationToken);
            }

            return new Lease(_open);
        }

        private sealed class Lease(bool acquired) : RateLimitLease
        {
            public override bool IsAcquired => acquired;

            public override IEnumerable<string> MetadataNames => [];

            public override bool TryGetMetadata(string metadataName, out object? metadata)
            {
                metadata = null;
                return false;
            }

            protected override void Dispose(bool disposing)
            {
            }
        }
    }
}
