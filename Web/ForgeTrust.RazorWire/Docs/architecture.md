# RazorWire Architecture

RazorWire keeps application decisions on the server and updates the browser with HTML. A controller decides what changes. Razor renders those changes, and Turbo applies the returned HTML to a frame, a page region, or a set of subscribers.

Select a node in the overview to open the related view. The individual walkthroughs below trace the sidebar, counter, and chat through the [MVC example](../../../examples/razorwire-mvc/README.md).

:::likec4 razorwire index
The overview follows server-rendered HTML through MVC, RazorWire, and the browser. The frame, form response, and live channel each give that HTML a different destination.
:::

## Load the sidebar

The initial page response includes a placeholder and a lazy Turbo Frame. When the sidebar becomes visible, its own GET renders the counter component. The response contains the same frame ID as the request expects, so Turbo can replace the placeholder.

:::likec4 razorwire sidebar
Step through the request for the page, then the request for the sidebar. Open the step note on the Razor view call to see where the counter markup comes from.
:::

[Read the island API](../README.md#rwisland) and see how [refreshes interact with live stream updates](swr-stream-ordering.md).

## Update the counter

The counter form sends one POST. The controller validates the request and can return a stream with multiple HTML updates for the submitting tab. A browser that submits a regular HTML form follows the redirect path in the same action.

:::likec4 razorwire counter
Compare the Turbo Stream branch with the ordinary HTML submission. The stream replaces both score labels and the hidden value needed for the next request.
:::

See [form interactions](form-interactions.md) and [antiforgery for RazorWire forms](antiforgery.md).

## Broadcast a chat message

The sender and subscribers receive separate responses. The POST response resets the sender's form. An event on the Server-Sent Events channel prepends the rendered message for each subscriber. A sender who also subscribes may see either response arrive first.

:::likec4 razorwire chat
Follow the POST and the stream subscription independently. The parallel fragment shows the form reset and the delivery of the message to subscribers.
:::

Read [stream authorization](stream-authorization.md) for the checks that run before a subscriber is admitted.

## Choose browser behavior and hosting

:::likec4 razorwire enhancements
Use a built-in behavior for routine interactions, a page-scoped behavior for application logic, or an app-owned module when the behavior needs its own lifecycle.
:::

:::likec4 razorwire hosting
A hosted MVC app can serve the whole page. A static export can carry the docs and viewer assets. A hybrid site routes its live actions to the running application.
:::

See [hybrid hosting](hybrid-hosting.md) for the boundaries between exported content and live endpoints. The diagrams are generated from the [RazorWire LikeC4 model](https://github.com/forge-trust/AppSurface/blob/main/Web/ForgeTrust.RazorWire/Docs/razorwire.c4).
