# AppSurface Flow Approval Example

This example shows the first local-development path for AppSurface Flow: define a typed graph, run until a wait, then resume the same node with an external event.

Run it from the repository root:

```bash
dotnet run --project examples/flow-approval-local/FlowApprovalLocalExample.csproj
```

Expected output:

```text
Waiting: approval-submitted
Completed: approved
```

## Resume the review

In [Program.cs](https://github.com/forge-trust/AppSurface/blob/main/examples/flow-approval-local/Program.cs),
`RunAsync` returns control to the caller when `review` waits. The caller passes the saved node ID and context
back to `ResumeAsync` with an `approval-submitted` event. Try changing `payload: true` to `payload: false`
to exercise the denial branch.

:::likec4 appsurface approval
The runner calls the same review node twice. The first call requests a wait. On the second call, true completes the request and false returns the approval.denied fault.
:::

The [in-memory runner](../../Flow/ForgeTrust.AppSurface.Flow/README.md) keeps this example local.
Restarting the process loses the waiting state. The node requests a 24-hour timeout, but the example
does not schedule a timer. See [Flow hosting options](../../Flow/README.md) for persistence and timers
or the [Durable Task adapter](../../Flow/ForgeTrust.AppSurface.Flow.DurableTask/README.md) if your host already
uses Durable Task.

Compare this event carrying a decision with the [Durable worker's empty wake](../../start-here/durable-worker.md#follow-one-work-item).
