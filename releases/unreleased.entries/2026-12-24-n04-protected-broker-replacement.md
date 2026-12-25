<!-- appsurface:unreleased-entry section="taking-shape" -->

- The isolated Observation worker now has a [Linux qualification case for N04](../../tools/ForgeTrust.AppSurface.Evidence.Observation.Qualification/native/procedures/slot/README.md#protected-broker-replacement). It checks that after READY the worker rejects a different test peer before sending any request bytes. The [supervision matrix](../../Evidence/ForgeTrust.AppSurface.Evidence.Supervision/README.md#protected-broker-replacement) describes the required receipts. Only the N01–N03 baseline supplies a coverage replay.
