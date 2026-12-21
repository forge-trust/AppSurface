# AppSurface architecture

You can run the [web example](../examples/web-app/README.md), read this guide in the
[Docs host](../Web/ForgeTrust.AppSurface.Docs.RepositoryHost/README.md), or ask
[EvidenceHost](../start-here/evidencehost.md) which checks a change needs. Each uses a different part
of the same checkout. You can run them independently.

:::likec4 appsurface index
The repository supplies startup code to the web app, guides and API source to Docs, and policy to the evidence CLI. Hover over or tap one of those three boxes, then choose **Navigate to view** to follow that path.
:::

## Find the code behind a decision

Choose a question to open the diagram in its guide. On a small screen, use **Zoom In** to read the labels.
On a sequence, choose **Start** to follow one step at a time. The last column points to the corresponding
code in the checkout.

| Question | What to look for | Start in the source |
| --- | --- | --- |
| [Where did OpenAPI come from?](glossary.md#dependent-module) | The root adds Scalar. Scalar adds OpenAPI. | [`RegisterDependentModules`](https://github.com/forge-trust/AppSurface/blob/main/Web/ForgeTrust.AppSurface.Web.Scalar/AppSurfaceWebScalarModule.cs) |
| [Who maps each route?](../start-here/first-success-path.md#repo-first-path) | The root module maps `/module`. The entry point maps `/`. | [`ConfigureEndpoints`](https://github.com/forge-trust/AppSurface/blob/main/examples/web-app/ExampleModule.cs) |
| [Who decides access?](../start-here/auth-adoption-ladder.md#adopt-without-changing-enforcement) | The API and Razor view each ask ASP.NET Core about `OperatorsOnly`. | [Policy registration](https://github.com/forge-trust/AppSurface/blob/main/examples/auth-web-razorwire-proof/Program.cs) |
| [Which browser tab gets the HTML?](../Web/ForgeTrust.RazorWire/Docs/architecture.md#broadcast-a-chat-message) | The POST replies to the sender. A live channel reaches subscribers. | [`PublishMessage`](https://github.com/forge-trust/AppSurface/blob/main/examples/razorwire-mvc/Controllers/ReactivityController.cs) |
| [Did my Work succeed?](../start-here/durable-worker.md#follow-one-work-item) | `Completed` describes the pump run. Look up the stored result by scope and Work ID to check for `Succeeded`. | [`FirstDurableWorkTests`](https://github.com/forge-trust/AppSurface/blob/main/Durable/ForgeTrust.AppSurface.Durable.Templates/content/durable-worker/tests/AppSurfaceDurableWorker.Tests/FirstDurableWorkTests.cs) |
| [What resumes an approval?](../examples/flow-approval-local/README.md#resume-the-review) | The caller supplies the waiting node, context and decision event. | [`ResumeAsync`](https://github.com/forge-trust/AppSurface/blob/main/examples/flow-approval-local/Program.cs) |
| [What does a passing check prove?](../start-here/evidencehost.md#from-a-change-to-a-claim) | The plan defines the obligations. The manifest records the claim. | [`EvidencePlanner.Resolve`](https://github.com/forge-trust/AppSurface/blob/main/Evidence/ForgeTrust.AppSurface.Evidence.Planner/EvidencePlanner.cs) |
| [How did this diagram get here?](../Web/ForgeTrust.AppSurface.Docs/use-appsurface-docs.md#publish-a-diagram-with-a-guide) | The Docs build compiles the model. A Markdown reference selects a view. | [`AppSurfaceDocsLikeC4Project`](https://github.com/forge-trust/AppSurface/blob/main/Web/ForgeTrust.AppSurface.Docs.RepositoryHost/ForgeTrust.AppSurface.Docs.RepositoryHost.csproj) |

## Read a diagram as text

Each guide includes a caption and a reference such as `:::likec4 appsurface startup`. To trace it in a
checkout or give a coding agent the same context, find `view startup` in the
[AppSurface model](https://github.com/forge-trust/AppSurface/tree/main/concepts/architecture).
For example, run `rg 'view startup' concepts/architecture` from the repository root.
The `model` blocks name the participants and link to the implementation. A regular view shows relationships.
A `dynamic view` lists the steps in order, with notes and alternative outcomes.

The first name selects the model. For `:::likec4 razorwire index`, use the
[RazorWire model](https://github.com/forge-trust/AppSurface/blob/main/Web/ForgeTrust.RazorWire/Docs/razorwire.c4).
Both models have an `index` view.
