# Integration manifests

An integration manifest (`<Name>.manifest.yaml`) is a YAML file that describes what an integration instruments: its identity, NuGet packages, operation categories, and backend systems. Tools use it to list Datadog integrations without parsing tracer code. The tracer doesn't load it at runtime.

For an example, see [`Npgsql.manifest.yaml`](../../tracer/src/Datadog.Trace/ClrProfiler/AutoInstrumentation/AdoNet/Npgsql/Npgsql.manifest.yaml).

## Schema

All Datadog tracing libraries share the public [Integration Manifest v1 JSON Schema](https://github.com/DataDog/schema/blob/main/integration-manifest/v1/manifest.schema.json). It is the source of truth for required fields, formats, and allowed `category` and `systems` values. The raw file is at:

```text
https://raw.githubusercontent.com/DataDog/schema/main/integration-manifest/v1/manifest.schema.json
```

Whether you write a manifest by hand or with a coding agent, fetch the current schema first. Don't rely on memory or copy values from other manifests, because the allowed values change over time.

## Adding or updating a manifest

1. Fetch the schema and read the field descriptions. To choose `category` and `systems` values, follow the `x-category-*` and `x-system-*` annotations, which define when each value applies.
2. Read the integration's source and fill in the fields using the [.NET conventions](#net-conventions) below. Write `description` as one sentence, usually starting with "Instruments", that covers the main operations and any optional Datadog features. Leave out library features that the integration doesn't instrument.
3. Validate the file against the schema with any JSON Schema draft-07 validator. The [schema README](https://github.com/DataDog/schema/blob/main/integration-manifest/README.md#usage) has a command-line example. Fix every error before you commit.

Use `systems: []` when no listed system applies or the backend is chosen at runtime, and `category: [other]` when no listed category applies. Never invent a value. To add one to the schema, follow [Proposing a value](https://github.com/DataDog/schema/blob/main/integration-manifest/README.md#proposing-a-value) in the schema README.

Most changes to an existing integration, such as bug fixes, new tags, and new supported versions, don't affect its manifest. Update it in the same pull request when the integration's packages, kinds of operations, supported backends, or name change, or when `description` is no longer accurate.

## .NET conventions

The schema doesn't check these rules:

- **Location**: put the manifest next to the integration's source, usually in `tracer/src/Datadog.Trace/ClrProfiler/AutoInstrumentation/<IntegrationName>/`.
- **`name`**: use the exact [`IntegrationId`](../../tracer/src/Datadog.Trace/Configuration/IntegrationId.cs) member, and use the same value for `<Name>` in the file name. Some members don't need a manifest: those that another manifest covers (`HttpMessageHandler` covers `HttpSocketsHandler`), security-only members such as `Ssrf`, tracer features such as `TraceAnnotations`, and members that instrument Datadog's own assemblies, such as `DatadogTraceManual`.
- **`display_name`**: use the official product name, such as `Amazon S3`, not the `IntegrationId` spelling.
- **`packages`**: list the NuGet packages that provide the instrumented assemblies, including any metapackage that users install to get them (`Grpc` for `Grpc.Core`). Leave out assemblies that are instrumented only for security features. [`IntegrationGroups.cs`](../../tracer/build/_build/Honeypot/IntegrationGroups.cs) is a good starting point, but check its mappings against NuGet. Use `[]` when the assemblies come only with .NET or .NET Framework, such as `System.Web`.
- **`creation_date`**: use the author date of the first commit that added working automatic instrumentation. Refactors, renames, and file moves don't reset it. Quote the value (`'2020-02-21'`), because some YAML parsers and validators treat an unquoted date as a date instead of a string.
- **Order**: keep the fields in the same order as the schema's `required` list, and sort `packages`, `category`, and `systems` alphabetically (case-sensitive, uppercase first).
