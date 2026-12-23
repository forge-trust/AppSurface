using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using ForgeTrust.AppSurface.Durable.PostgreSql;
using Npgsql;
using Xunit.Abstractions;

namespace ForgeTrust.AppSurface.Cli.Tests;

public sealed partial class DurableSchemaPreflightIntegrationTests
{
    private static string SocketProbeConnectionString(int port, int timeoutSeconds) =>
        new NpgsqlConnectionStringBuilder
        {
            Host = "127.0.0.1",
            Port = port,
            Database = "unused",
            Username = "unused",
            Password = "unused",
            SslMode = SslMode.Disable,
            Pooling = true,
            Enlist = true,
            Multiplexing = true,
            Timeout = timeoutSeconds,
            CommandTimeout = timeoutSeconds,
        }.ConnectionString;

    private sealed class SilentPostgresPeer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly TaskCompletionSource _startupBytesObserved =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _clientClosed =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task _server;
        private Socket? _client;
        private int _disposed;

        internal SilentPostgresPeer()
        {
            _listener.Start();
            _server = ServeAsync();
        }

        internal int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        internal Task StartupBytesObserved => _startupBytesObserved.Task;

        /// <summary>Waits for the physical close within the original preflight deadline, including time already spent opening.</summary>
        /// <param name="elapsed">Time since the test began measuring the operation or caller cancellation.</param>
        /// <exception cref="TimeoutException">The connection is still open when the budget expires.</exception>
        internal Task WaitForClientCloseAsync(TimeSpan elapsed)
        {
            var remaining = DurableSchemaPreflightVerifier.TotalTimeout - elapsed;
            return _clientClosed.Task.WaitAsync(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
        }

        private async Task ServeAsync()
        {
            try
            {
                using var client = await _listener.AcceptSocketAsync(_stop.Token);
                _client = client;
                var buffer = new byte[4096];
                while (true)
                {
                    var received = await client.ReceiveAsync(buffer.AsMemory(), SocketFlags.None, _stop.Token);
                    if (received == 0)
                    {
                        _clientClosed.TrySetResult(true);
                        return;
                    }

                    _startupBytesObserved.TrySetResult();
                    // Consume the real PostgreSQL startup bytes; deliberately send no server response.
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested)
            {
                _startupBytesObserved.TrySetCanceled(_stop.Token);
                _clientClosed.TrySetCanceled(_stop.Token);
            }
            catch (SocketException) when (_stop.IsCancellationRequested)
            {
                _startupBytesObserved.TrySetCanceled(_stop.Token);
                _clientClosed.TrySetCanceled(_stop.Token);
            }
            catch (ObjectDisposedException) when (_stop.IsCancellationRequested)
            {
                _startupBytesObserved.TrySetCanceled(_stop.Token);
                _clientClosed.TrySetCanceled(_stop.Token);
            }
            catch (SocketException exception)
            {
                _startupBytesObserved.TrySetException(exception);
                _clientClosed.TrySetResult(true);
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            using (_stop)
            {
                _stop.Cancel();
                _listener.Stop();
                _client?.Dispose();
                await _server;
            }
        }
    }
    /// <summary>Groups deadline, connection, backend-exit, and expensive role-flag scenarios for parallel scheduling.</summary>
    public sealed class LongRunningPreflightTests
    {
        private readonly ITestOutputHelper _output;

        public LongRunningPreflightTests(ITestOutputHelper output)
        {
            _output = output;
        }

        // Value: protects=cancelled readers exit while the preceding writer remains fenced;
        // fails_when=server-exit observation is skipped or accepts a retained real backend;
        // why_new=ordinary cancellation cannot force the client-close/backend-exit ordering;
        // seam=server observation only; no_claim=the retained session models visibility, not a verifier leak.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Cancelled_preflight_observes_backend_exit_while_writer_fence_remains_held(bool backendExits)
        {
            await using var fixture = await Fixture.CreateAsync();
            const string readerName = "issue845-cancelled-reader";
            var settings = new NpgsqlConnectionStringBuilder(fixture.OwnerConnection)
            {
                Pooling = false,
                ApplicationName = readerName,
            };
            await using var retainedSession = new NpgsqlConnection(settings.ConnectionString);
            await retainedSession.OpenAsync();
            var observedBackend = false;
            var error = await Record.ExceptionAsync(async () =>
                await AssertCancellationWhileWriterFenceAsync(fixture, sessionObserved: async () =>
                {
                    observedBackend = true;
                    if (backendExits)
                    {
                        // Release only after a real nonzero observation; no timer determines success.
                        await retainedSession.CloseAsync();
                    }
                }));

            _output.WriteLine($"cancelled-session backend_exits={backendExits} observed={observedBackend} failure={error?.GetType().Name ?? "none"}");
            Assert.True(observedBackend);
            if (backendExits)
            {
                Assert.Null(error);
                Assert.Equal(0, await fixture.CountSessionsAsync(readerName));
            }
            else
            {
                Assert.IsType<TimeoutException>(error);
                Assert.Equal(1, await fixture.CountSessionsAsync(readerName));
            }
            await fixture.AssertNoFenceLocksAsync();
        }

        [Fact]
        public async Task Total_deadline_without_caller_cancellation_bounds_writer_wait_and_cleans_up_owned_resources()
        {
            await using var fixture = await Fixture.CreateAsync();
            await using var writer = await fixture.OpenOwnerConnectionAsync();
            await using var transaction = await writer.BeginTransactionAsync();
            await using (var command = new NpgsqlCommand("SELECT pg_catalog.pg_advisory_xact_lock(@key)", writer, transaction))
            {
                command.Parameters.AddWithValue("key", fixture.AdvisoryLockKey);
                await command.ExecuteNonQueryAsync();
            }

            const string readerName = "issue845-deadline-reader";
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            using var testSafety = new CancellationTokenSource(TimeSpan.FromSeconds(35));
            var error = await Record.ExceptionAsync(async () =>
                await fixture.RunAsync(RuntimeA, applicationName: readerName, cancellationToken: testSafety.Token));
            stopwatch.Stop();

            Assert.NotNull(error);
            Assert.IsNotType<TimeoutException>(error);
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(30), $"Preflight exceeded its 30-second total deadline: {stopwatch.Elapsed}");
            await transaction.CommitAsync();
            await fixture.AssertNoFenceLocksAsync();
            Assert.Equal(0, await fixture.CountSessionsAsync(readerName));
            Assert.Equal(0, await fixture.CountPreflightSessionsAsync());
        }

        [Fact]
        public async Task Refused_real_socket_open_fails_without_a_backend_or_success()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();

            var elapsed = Stopwatch.StartNew();
            var error = await Record.ExceptionAsync(async () =>
                await DurableSchemaPreflightVerifier.VerifyAsync(
                    SocketProbeConnectionString(port, timeoutSeconds: 2), CreateRequest(), CancellationToken.None));
            elapsed.Stop();

            Assert.NotNull(error);
            Assert.True(elapsed.Elapsed < DurableSchemaPreflightVerifier.TotalTimeout,
                $"A refused loopback connect plus verifier cleanup took {elapsed.Elapsed}.");
        }

        [Fact]
        public async Task An_unclosed_client_cannot_extend_an_expired_preflight_deadline()
        {
            await using var peer = new SilentPostgresPeer();
            await Assert.ThrowsAsync<TimeoutException>(() =>
                peer.WaitForClientCloseAsync(DurableSchemaPreflightVerifier.TotalTimeout + TimeSpan.FromSeconds(1)));
        }

        [Fact]
        public async Task Stalled_real_socket_open_is_inside_the_28_second_work_and_30_second_total_budget()
        {
            await using var peer = new SilentPostgresPeer();
            using var testSafety = new CancellationTokenSource(TimeSpan.FromSeconds(35));
            var elapsed = Stopwatch.StartNew();
            var verify = DurableSchemaPreflightVerifier.VerifyAsync(
                SocketProbeConnectionString(peer.Port, timeoutSeconds: 28), CreateRequest(), testSafety.Token).AsTask();
            try
            {
                await peer.StartupBytesObserved.WaitAsync(TimeSpan.FromSeconds(5));
                var error = await Record.ExceptionAsync(async () => await verify);
                await peer.WaitForClientCloseAsync(elapsed.Elapsed);
                elapsed.Stop();
                Assert.NotNull(error);
                Assert.True(elapsed.Elapsed >= TimeSpan.FromSeconds(20),
                    $"The silent peer did not hold the real open path long enough: {elapsed.Elapsed}.");
                Assert.True(elapsed.Elapsed < DurableSchemaPreflightVerifier.TotalTimeout,
                    $"Open plus verifier cleanup exceeded the total budget: {elapsed.Elapsed}.");
            }
            finally
            {
                testSafety.Cancel();
                try { await peer.DisposeAsync(); }
                finally
                {
                    _ = await Record.ExceptionAsync(async () => await verify);
                }
            }
        }

        [Fact]
        public async Task Caller_cancel_during_real_stalled_open_closes_the_socket_and_returns_promptly()
        {
            await using var peer = new SilentPostgresPeer();
            using var cancellation = new CancellationTokenSource();
            var verify = DurableSchemaPreflightVerifier.VerifyAsync(
                SocketProbeConnectionString(peer.Port, timeoutSeconds: 10), CreateRequest(), cancellation.Token).AsTask();
            try
            {
                await peer.StartupBytesObserved.WaitAsync(TimeSpan.FromSeconds(5));
                var elapsed = Stopwatch.StartNew();
                cancellation.Cancel();
                var error = await Record.ExceptionAsync(async () => await verify);
                await peer.WaitForClientCloseAsync(elapsed.Elapsed);
                elapsed.Stop();
                Assert.NotNull(error);
                Assert.True(elapsed.Elapsed < DurableSchemaPreflightVerifier.TotalTimeout,
                    $"Open cancellation, Npgsql close, and verifier cleanup took {elapsed.Elapsed}.");
            }
            finally
            {
                cancellation.Cancel();
                try { await peer.DisposeAsync(); }
                finally
                {
                    _ = await Record.ExceptionAsync(async () => await verify);
                }
            }
        }

        [Fact]
        public async Task Successful_preflight_elapsed_includes_nonpooled_physical_close_and_fence_release()
        {
            await using var fixture = await Fixture.CreateAsync();
            const string applicationName = "issue845-successful-physical-close";
            using var completionDeadline = new CancellationTokenSource(DurableSchemaPreflightVerifier.TotalTimeout);
            var elapsed = Stopwatch.StartNew();
            var result = await fixture.RunAsync(RuntimeA, applicationName: applicationName, cancellationToken: completionDeadline.Token);

            Assert.Empty(result.FailedChecks);
            await fixture.AssertNoFenceLocksAsync();
            // Client close has no server acknowledgement; observe backend exit within the same total budget.
            await fixture.WaitForSessionExitAsync(applicationName, completionDeadline.Token);
            Assert.Equal(0, await fixture.CountPreflightSessionsAsync());
            elapsed.Stop();
            Assert.True(elapsed.Elapsed < DurableSchemaPreflightVerifier.TotalTimeout,
                $"Successful preflight including nonpooled connection disposal took {elapsed.Elapsed}.");
        }

        // Value: protects=rejected preflight observes server exit before asserting no sessions;
        // fails_when=the rejection helper bypasses its bounded server observation;
        // why_new=ordinary error cases cannot force PostgreSQL close acknowledgement ordering;
        // seam=none; no_claim=the retained connection models delayed backend visibility, not a production leak.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Rejected_preflight_observes_delayed_backend_exit_before_asserting_no_sessions(bool backendExits)
        {
            await using var fixture = await Fixture.CreateAsync();
            await fixture.MutateAsync("ALTER SCHEMA appsurface_durable OWNER TO preflight_runtime_a");
            var retainedSettings = new NpgsqlConnectionStringBuilder(fixture.OwnerConnection)
            {
                Pooling = false,
                ApplicationName = $"issue845-{Owner}",
            };
            await using var retainedSession = new NpgsqlConnection(retainedSettings.ConnectionString);
            await retainedSession.OpenAsync();

            var observationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseObservation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.BeforeSessionExitObservationAsync = async () =>
            {
                observationStarted.TrySetResult();
                await releaseObservation.Task;
            };
            var assertion = AssertConnectionRejectedAsync(fixture, Owner, "42501");
            try
            {
                await Task.WhenAny(observationStarted.Task, assertion).WaitAsync(TimeSpan.FromSeconds(10));
                Assert.True(observationStarted.Task.IsCompletedSuccessfully,
                    "The rejection assertion ran before observing PostgreSQL backend exit.");
                Assert.False(assertion.IsCompleted);
                Assert.True(await fixture.CountSessionsAsync($"issue845-{Owner}") > 0);
                if (backendExits)
                {
                    await retainedSession.CloseAsync();
                }
                releaseObservation.TrySetResult();
                if (backendExits)
                {
                    await assertion;
                }
                else
                {
                    await Assert.ThrowsAsync<TimeoutException>(async () => await assertion);
                    Assert.True(await fixture.CountSessionsAsync($"issue845-{Owner}") > 0);
                    await retainedSession.CloseAsync();
                    using var completionDeadline = new CancellationTokenSource(DurableSchemaPreflightVerifier.TotalTimeout);
                    await fixture.WaitForSessionExitAsync($"issue845-{Owner}", completionDeadline.Token);
                }
                await fixture.AssertNoFenceLocksAsync();
                Assert.Equal(0, await fixture.CountPreflightSessionsAsync());
            }
            finally
            {
                await retainedSession.CloseAsync();
                releaseObservation.TrySetResult();
                _ = await Record.ExceptionAsync(async () => await assertion);
            }
        }

        /// <summary>Proves the rejection helper waits while a matching backend remains visible.</summary>
        [Fact]
        public async Task Rejected_connection_waits_for_visible_backend_exit_before_asserting_zero_sessions()
        {
            await using var fixture = await Fixture.CreateAsync(pairCount: 1);
            await fixture.MutateAsync("REVOKE USAGE ON SCHEMA appsurface_durable FROM preflight_runtime_a");
            var applicationName = $"issue845-{RuntimeA}";
            using var deadline = new CancellationTokenSource(DurableSchemaPreflightVerifier.TotalTimeout);
            var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            // Hold a separate backend under the caller name to force the server-observation window; this tests the exit barrier without relying on natural teardown timing.
            await using var held = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(fixture.OwnerConnection)
            {
                ApplicationName = applicationName,
                Pooling = false,
            }.ConnectionString);
            await held.OpenAsync(deadline.Token);

            var rejected = AssertConnectionRejectedAsync(fixture, RuntimeA, "42501", () =>
            {
                observed.TrySetResult();
                return Task.CompletedTask;
            }, deadline.Token);
            try
            {
                await Task.WhenAny(observed.Task, rejected).WaitAsync(deadline.Token);
                if (rejected.IsCompleted)
                {
                    await rejected;
                }
                Assert.True(observed.Task.IsCompletedSuccessfully);
                Assert.False(rejected.IsCompleted);
            }
            finally
            {
                await held.CloseAsync();
            }

            await rejected;
            Assert.Equal(0, await fixture.CountSessionsAsync(applicationName));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Rejected_connection_observation_requires_the_backend_to_exit(bool retainBackend)
        {
            await using var fixture = await Fixture.CreateAsync();
            await fixture.MutateAsync("ALTER SCHEMA appsurface_durable OWNER TO preflight_runtime_b");
            var applicationName = $"issue845-{Owner}";
            var settings = new NpgsqlConnectionStringBuilder(fixture.OwnerConnection)
            {
                ApplicationName = applicationName,
                Pooling = false,
            };
            await using var heldBackend = new NpgsqlConnection(settings.ConnectionString);
            await heldBackend.OpenAsync();
            Assert.Equal(1, await fixture.CountSessionsAsync(applicationName));
            var observedBackend = false;

            var error = await Record.ExceptionAsync(async () =>
                await AssertConnectionRejectedAsync(fixture, Owner, "42501", sessionObserved: async () =>
                {
                    observedBackend = true;
                    if (!retainBackend)
                    {
                        // Release only after the observer sees the backend; no sleep or scheduling assumption.
                        await heldBackend.CloseAsync();
                    }
                }));

            _output.WriteLine(
                $"session-exit retain_backend={retainBackend} observed_backend={observedBackend} " +
                $"failure_type={error?.GetType().Name ?? "none"} remaining_sessions={await fixture.CountSessionsAsync(applicationName)}");
            Assert.True(observedBackend);
            if (retainBackend)
            {
                Assert.IsType<TimeoutException>(error);
                Assert.Equal(1, await fixture.CountSessionsAsync(applicationName));
            }
            else
            {
                Assert.Null(error);
                Assert.Equal(0, await fixture.CountSessionsAsync(applicationName));
            }
        }

        [Theory]
        [InlineData("NOLOGIN")]
        [InlineData("SUPERUSER")]
        [InlineData("CREATEDB")]
        [InlineData("CREATEROLE")]
        [InlineData("REPLICATION")]
        [InlineData("BYPASSRLS")]
        public async Task Forbidden_flags_on_first_runtime_fail_for_every_connectable_caller(string flag)
        {
            const int pairIndex = 1;
            await using var fixture = await Fixture.CreateAsync();
            var target = Fixture.RuntimeRole(pairIndex);
            await fixture.MutateAsync($"ALTER ROLE {target} {flag}");

            IReadOnlyDictionary<string, string>? unavailableCallers = flag == "NOLOGIN"
                ? new Dictionary<string, string>(StringComparer.Ordinal) { [target] = "28000" }
                : null;
            var expected = $"runtime_role[pair={pairIndex},role=\"{target}\"]";
            await AssertFailureForEveryCallerAsync(
                fixture,
                "runtime_role",
                expectedFailurePrefix: expected,
                unavailableCallers: unavailableCallers);
        }
    }
}
