<!-- appsurface:unreleased-entry section="included" -->

- [Observability](../../Observability/ForgeTrust.AppSurface.Observability/README.md#installation) and new
  [Durable workers](../durable-worker-template-shape-v1.md) use OpenTelemetry 1.22.0. If you manage versions
  centrally, update `OpenTelemetry`, `OpenTelemetry.Extensions.Hosting` and
  `OpenTelemetry.Exporter.OpenTelemetryProtocol` together. Existing workers keep their own pins.
  Review the [changes to baggage propagation and simple OTLP export](https://github.com/open-telemetry/opentelemetry-dotnet/blob/core-1.22.0/RELEASENOTES.md#1220)
  if you use those features.
