# ForgeTrust.AppSurface.Caching

Caching primitives for AppSurface applications built on top of `Microsoft.Extensions.Caching.Memory`.

## Overview

This package provides a small, focused caching layer for AppSurface modules. It is designed for scenarios where you want consistent memoization behavior, cache policies, and a module you can register into the AppSurface startup pipeline.

<!-- appsurface-release-guidance: begin -->
## Release Guidance

AppSurface ships as a coordinated package family. Before installing this package
from a prerelease feed, check the [package chooser](https://github.com/forge-trust/AppSurface/blob/main/packages/README.md) and [release hub](https://github.com/forge-trust/AppSurface/blob/main/releases/README.md)
for current release risk, migration guidance, and readiness.
<!-- appsurface-release-guidance: end -->
## Key Types

- **`AppSurfaceCachingModule`**: Registers the package services into the AppSurface module system.
- **`IMemo` / `Memo`**: Memoization helpers for caching computed values and async results.
- **`CachePolicy`**: A simple policy object for configuring expiration and cache behavior.

## Usage

In the class that implements [`IAppSurfaceModule`](../../ForgeTrust.AppSurface.Core/IAppSurfaceModule.cs),
register the caching dependency in `RegisterDependentModules`. `AppSurfaceCachingModule` calls
`AddMemoryCache()` and registers `IMemo` for injection into application services.

```csharp
public void RegisterDependentModules(ModuleDependencyBuilder builder)
{
    builder.AddModule<AppSurfaceCachingModule>();
}
```

Use `IMemoryCache` directly inside caching infrastructure or at a framework integration point that cannot take
`IMemo`. Keep one owner for each cached snapshot. In [AppSurface Docs](https://github.com/forge-trust/AppSurface/blob/main/Web/ForgeTrust.AppSurface.Docs/README.md),
`DocAggregator` owns the document and search-index caches so controllers can read the same snapshot.

For an expensive lookup, inject `IMemo` and choose how long to keep the result.

```csharp
var result = await memo.GetAsync(
    () => LoadDocsAsync(),
    CachePolicy.Absolute(TimeSpan.FromMinutes(5)));
```

Use stale-while-revalidate for expensive values that should stay responsive after their freshness window expires:

```csharp
var result = await memo.GetAsync(
    () => LoadDocsAsync(),
    CachePolicy.AbsoluteWithStaleWhileRevalidate(
        freshDuration: TimeSpan.FromMinutes(5),
        staleDuration: TimeSpan.FromMinutes(5)));
```

## Notes

### Deterministic freshness transitions

The constructors without an explicit clock use `TimeProvider.System`. Both overloads that accept a `TimeProvider` use it to store and compare fresh/stale timestamps. Pass a positive failure-cache duration to override the default. The overload with a `TimeSpan?` duration also accepts `null` to use Memo's default. These constructors borrow the required cache and clock and retain the existing cache policies and cancellation semantics.

Use the explicit overload when verifying phase boundaries or coordinating an application's existing clock. Configure the supplied `MemoryCache` with an `ISystemClock` adapter backed by that **same** provider through `MemoryCacheOptions.Clock`. `Memo` does not replace the cache's expiration clock. Two independent clocks can evict an entry while Memo still considers it stale, or classify an entry as expired while its cache still retains it. Move a custom clock forward only; ordinary constructors require no adapter or configuration change.

Clock advancement changes logical freshness, not task completion. Hold/release the actual factory independently, join caller tasks, and verify both a stale caller's immediate old value and an expired caller's awaited failure. Increasing a delay or TTL does not establish which phase a scheduled continuation observed. The [Docs snapshot regression control](https://github.com/forge-trust/AppSurface/blob/main/Web/ForgeTrust.AppSurface.Docs.Tests/RecommendationSnapshotTests.cs) uses the real Memo and MemoryCache with a shared clock to check these cases without a wall-clock race.

[`Memo.DrainBackgroundRefreshesAsync(CancellationToken)`](https://github.com/forge-trust/AppSurface/blob/main/Caching/ForgeTrust.AppSurface.Caching/Memo.cs) joins a snapshot of original refresh tasks already registered by completed stale reads. Completion means those tasks ended, including failed or cancelled refreshes; it does not mean a refresh succeeded or supply a cached value. Stale-refresh errors remain observed, while expired caller refreshes continue to propagate their own failures. Caller cancellation stops only the drain wait; accepted factories remain owned by their original tasks. No timeout or fresh TTL is created.

### Explicit refresh scopes

Use the concrete `Memo` API when several related reads need one lifecycle boundary. `MemoRefreshScope` is a reference-identity group that becomes part of each scoped cache key, so equal keys in different scopes do not share entries. A scope can be passed to more than one `Memo` instance. Per-key single-flight remains at each `Memo` instance. `scope.DrainBackgroundRefreshesAsync()` joins the scope's registered background refreshes across those instances, including after a participating `Memo` has been disposed. `memo.DrainScopedBackgroundRefreshesAsync(scope)` forwards to the scope. `memo.DrainBackgroundRefreshesAsync()` joins ungrouped refreshes and scoped refreshes started by that particular `Memo`.

`GetScopedAsync` returns the value available to the read and an optional `CommitReceipt`. Fresh cache hits have no receipt. If a cold-miss factory faults or observes cancellation, `GetScopedAsync` throws before returning a `MemoScopedRead`, so the caller handles the exception and has no receipt to await. When a foreground factory returns normally and the read returns, its producer result carries a receipt reporting whether the cache retained its write. A stale read returns immediately with the old value and a receipt shared by readers of that same refresh. Its detached refresh receipt settles with `Committed == false` if the factory faults or is canceled, the scope closes before commit, a replacement supersedes the refresh, or the backing cache rejects the write. A successful receipt contains the replacement value and means the backing cache retained the exact entry. A foreground producer can still return its computed value when the cache rejects its write, with a receipt reporting that the value was not committed.

If a foreground factory observes caller cancellation, that cancellation applies to its caller and another reader can compute the key immediately. Factory failures still use the configured failure-cache duration.

The scope cutoff is atomic and nonblocking. `Close()` does not cancel admitted factories or wait for cache callbacks. A commit that observes the scope open inside its commit gate wins admission and may finish after `Close()` returns. A later commit observes the closed scope and is rejected. The owner must join accepted read calls because a winning synchronous cache write can still be finishing after the cutoff. Refresh-task tracking uses a separate synchronization gate, so a drain snapshot does not wait for a cache write callback.

Pass an owner-controlled cancellation token through the factory closure for detached refreshes. The token parameter supplied to a background factory is not the owner's cancellation token.

```csharp
var scope = new MemoRefreshScope();
var read = await memo.GetScopedAsync(
    scope,
    documentId,
    (id, _) => RefreshDocumentAsync(id, ownerCancellationToken),
    CachePolicy.AbsoluteWithStaleWhileRevalidate(
        TimeSpan.FromMinutes(5),
        TimeSpan.FromMinutes(5)));

if (read.CommitReceipt is { } receipt)
{
    var (committed, value) = await receipt;
}
```

For shutdown, stop issuing reads, call `scope.Close()`, join every accepted scoped read task, record any task faults or cancellations, and continue to drain the scope's background refreshes. The drain token cancels only the wait. If the deadline expires while a refresh is still running, keep the `Memo` and its cache alive until that refresh reaches a terminal state. The following fragment assumes `acceptedScopedReadTasks` is a materialized collection and `logger` is the host's logger.

```csharp
scope.Close();
var acceptedReads = Task.WhenAll(acceptedScopedReadTasks);
try
{
    await acceptedReads;
}
catch (Exception)
{
    foreach (var acceptedRead in acceptedScopedReadTasks)
    {
        if (acceptedRead.IsFaulted)
        {
            logger.LogError(acceptedRead.Exception, "An accepted scoped read failed during shutdown.");
        }
        else if (acceptedRead.IsCanceled)
        {
            logger.LogWarning("An accepted scoped read was canceled during shutdown.");
        }
    }
}

await scope.DrainBackgroundRefreshesAsync(shutdownToken); // Cancellation ends only the wait, so defer disposal until refreshes terminate.
memo.Dispose();
```

For deterministic observation or graceful shutdown, stop new requests, await already accepted read calls, drain their background snapshot under your existing cancellation/deadline, then dispose Memo and its borrowed cache. `Dispose()` closes admission, while admitted key-lock holders and waiters retain their shared permit until they exit. Disposal does not cancel or join factories. Grouped and ungrouped holders and waiters observe `ObjectDisposedException` when they reach the next disposed-state check. Reads accepted later are outside the drain snapshot. The [Memo ownership controls](https://github.com/forge-trust/AppSurface/blob/main/Caching/ForgeTrust.AppSurface.Caching.Tests/MemoTests.cs) hold real refreshes and verify pending drainage, cancellation without factory cancellation, publication after a join, and disposal behavior for grouped and ungrouped readers.

The owner of a concrete `Memo` configures its clock and can drain all refreshes started by that instance. `IMemo` remains the read API. The default module registration uses the system clock. Registering a `TimeProvider` alone does not configure Memo or the cache. If a host needs a custom clock or instance-wide shutdown drainage, register an instance before the module configures its defaults, retain that same instance in the host, and expose it to readers as `IMemo`:

```csharp
// sharedClock is the host's TimeProvider; sharedCache uses an ISystemClock adapter over it.
var ownedMemo = new Memo(sharedCache, TimeSpan.FromSeconds(1), sharedClock);
services.AddSingleton<IMemo>(ownedMemo);

// After the host has stopped and joined accepted reads:
await ownedMemo.DrainBackgroundRefreshesAsync(shutdownToken);
ownedMemo.Dispose();
// The host also disposes sharedCache when its other users have stopped.
```

The host owns disposal of an instance supplied to dependency injection this way. Consumers with a custom `IMemo` implementation retain that implementation's lifecycle contract.

### General notes

- The package builds on `Microsoft.Extensions.Caching.Memory`, so it works well for in-process application caching.
- `CachePolicy.AbsoluteWithStaleWhileRevalidate` returns the stale value immediately during the stale window and starts one background refresh for that cache key. If the background refresh fails, the stale value remains available until the stale window ends.
- Stale-while-revalidate is supported for absolute-expiration policies. Sliding expiration does not have a stable revalidation moment, so use `CachePolicy.AbsoluteWithStaleWhileRevalidate(...)` or `CachePolicy.Absolute(...).WithStaleWhileRevalidate(...)`.
- `Memo` constructors without an explicit clock use system UTC. The public `Memo(IMemoryCache, TimeSpan? failureCacheDuration, TimeProvider)` overload supplies timestamps for fresh/stale comparisons. Configure the backing `MemoryCache` with the same clock and advance both together to test fresh, stale, and failure-expiration boundaries. The internal `Func<DateTimeOffset>` overload remains a test seam.
- This package is intentionally lightweight and fits best when you want simple, application-level caching rather than a distributed cache abstraction.
