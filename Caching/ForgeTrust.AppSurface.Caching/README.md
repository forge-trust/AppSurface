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

The existing `Memo(IMemoryCache)` and `Memo(IMemoryCache, TimeSpan failureCacheDuration)` constructors use `TimeProvider.System`. The explicit `Memo(IMemoryCache, TimeSpan failureCacheDuration, TimeProvider)` overload lets a host or test control the timestamps used to store and compare fresh/stale windows. The cache and clock must be nonnull, and the failure duration must be positive. It borrows both dependencies and retains the existing cache policies and cancellation semantics.

Use the explicit overload when verifying phase boundaries or coordinating an application's existing clock. Configure the supplied `MemoryCache` with an `ISystemClock` adapter backed by that **same** provider through `MemoryCacheOptions.Clock`. `Memo` does not replace the cache's expiration clock. Two independent clocks can evict an entry while Memo still considers it stale, or classify an entry as expired while its cache still retains it. Move a custom clock forward only; ordinary constructors require no adapter or configuration change.

Clock advancement changes logical freshness, not task completion. Hold/release the actual factory independently, join caller tasks, and verify both a stale caller's immediate old value and an expired caller's awaited failure. Increasing a delay or TTL does not establish which phase a scheduled continuation observed. The [Docs snapshot regression control](https://github.com/forge-trust/AppSurface/blob/main/Web/ForgeTrust.AppSurface.Docs.Tests/RecommendationSnapshotTests.cs) uses the real Memo and MemoryCache with a shared clock to check these cases without a wall-clock race.

[`Memo.DrainBackgroundRefreshesAsync(CancellationToken)`](https://github.com/forge-trust/AppSurface/blob/main/Caching/ForgeTrust.AppSurface.Caching/Memo.cs) joins a snapshot of original refresh tasks already registered by completed stale reads. Completion means those tasks ended, including failed or cancelled refreshes; it does not mean a refresh succeeded or supply a cached value. Stale-refresh errors remain observed, while expired caller refreshes continue to propagate their own failures. Caller cancellation stops only the drain wait; accepted factories remain owned by their original tasks. No timeout or fresh TTL is created.

### Explicit refresh scopes

Use the concrete `Memo` API when several related reads need one lifecycle boundary. `MemoRefreshScope` is a reference-identity group that becomes part of each scoped cache key, so equal keys in different scopes do not share entries. A scope can be passed to more than one `Memo` instance. Per-key single-flight remains at each `Memo` instance. `DrainScopedBackgroundRefreshesAsync(scope)` joins the background refreshes registered with that scope across those instances. `DrainBackgroundRefreshesAsync()` joins ungrouped refreshes and scoped refreshes started by that particular `Memo`.

`GetScopedAsync` returns the value available to the read and an optional `CommitReceipt`. Fresh cache hits have no receipt. A foreground producer that returns a value carries a receipt for its own write validation. A stale read returns immediately with the old value and a receipt shared by readers of that same refresh. A successful receipt contains the replacement value and means the backing cache retained the exact entry. Cancellation, supersession, a rejected cache write, or a factory fault settles the receipt without success. The value returned to the initiating read can still be useful when the cache rejects its write.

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

For shutdown, stop issuing reads, call `scope.Close()`, join and observe every accepted scoped read task, drain the scope's background refreshes, and then dispose the `Memo` and its borrowed cache after their other users have stopped.

```csharp
scope.Close();
await Task.WhenAll(acceptedScopedReadTasks);
await memo.DrainScopedBackgroundRefreshesAsync(scope, shutdownToken);
memo.Dispose();
```

For deterministic observation or graceful shutdown, stop new requests, await already accepted read calls, drain their background snapshot under your existing cancellation/deadline, then dispose Memo and its borrowed cache. Reads accepted later are outside that snapshot, and synchronous `Dispose` does not promise an asynchronous join. The [Memo ownership controls](https://github.com/forge-trust/AppSurface/blob/main/Caching/ForgeTrust.AppSurface.Caching.Tests/MemoTests.cs) hold a real refresh to verify pending drainage, cancellation without factory cancellation, and publication of the refreshed value after its original join.

Clock configuration and drainage belong to the concrete `Memo` owner; `IMemo` remains the read API. The default module registration uses the system clock. Registering a `TimeProvider` alone does not configure Memo or the cache. If a host needs a custom clock or explicit shutdown drainage, register an instance before the module configures its defaults, retain that same instance in the host, and expose it to readers as `IMemo`:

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
- `Memo` constructors without an explicit clock use system UTC. The public `Memo(IMemoryCache, TimeSpan failureCacheDuration, TimeProvider)` overload supplies timestamps for fresh/stale comparisons; configure the backing `MemoryCache` with the same clock. The internal `Func<DateTimeOffset>` overload remains a test seam. Advance both clocks together to test fresh, stale and failure-expiration boundaries; changing only the storage clock leaves stale-value classification on a different timeline. A custom clock does not change any duration or cache policy.
- This package is intentionally lightweight and fits best when you want simple, application-level caching rather than a distributed cache abstraction.
