# Assessments

A module can record what it concludes about an alert, service, resource, incident or change as an **assessment** that Pavellis Observability stores, cites and serves. The core ships no producer; a module registers its own.

## Registering a producer

```csharp
public sealed class ChangesProducer;   // a type of your module's own project

public void ConfigureServices(IModuleServicesBuilder module)
    => module.AddAssessmentProducer<ChangesProducer>("changes", "rule");
```

- `name` is `^[a-z0-9][a-z0-9-]{0,29}$`; the producer is `<module>.<name>`. A module has at most 10.
- `producerKind` is `rule`, `statistical`, `correlation` or `ai`. The kind `ai` is for modules named `ai-*`, and they write no other kind.
- `ChangesProducer` must be declared in the module's own assembly and registered once in the host. A breach stops the start with a `ModuleCompositionException`.

You then ask for `IAssessmentWriter<ChangesProducer>` (scoped). The host binds that writer to your module, its producer name and its kind when it composes. There is no plain or keyed `IAssessmentWriter`, and a write whose `Producer` or `ProducerKind` differs from the binding is refused (`producer`), so a module can't write as another module.

Analyzer **JOI0003** (shipped in the Extensibility package) fails your build when `IAssessmentWriter<T>` is named with a `T` that is not declared in your project.

What the analyzer and the binding do not prove:

- **The binding is per assembly.** The host checks that the producer type is declared in the registering module's assembly, so two modules compiled into one assembly can use each other's writers.
- **Outside the analyzer.** Reflection (`MakeGenericType` on another module's type), a descriptor lookup on `b.Services` followed by `GetService(Type)`, and `dynamic` are not seen by JOI0003. Modules are first-party and compiled in; these are left to review.
- **Test projects.** A test that mocks `IAssessmentWriter<T>` for a producer type it does not declare fails JOI0003. Suppress it there with `#pragma warning disable JOI0003` or `<NoWarn>JOI0003</NoWarn>` in the test project.

## What a write is checked for

Refusals come in this order; nothing is stored on one. `AssessmentWriteResult.Reason` is the code.

| Code | When |
|---|---|
| `producer` | `Producer` or `ProducerKind` differs from the binding |
| `subject` | the subject is not in the tenant, or the key already exists for another target or subject (a rewrite never moves an assessment) |
| `text` | a control or bidirectional-control character, an empty or over-long field (512 per text field, 256 per verification line, 128 for the key), more than 20 claims, 10 actions or 10 verification lines, more than 20 refs on a claim, a bad confidence level or a confidence outside 0 to 1 |
| `uncited` | a claim or action with no evidence ref |
| `unresolvable-ref` | a ref that is not written canonically (lower-case GUID without spaces, a known kind), or is not found, or was purged, in the tenant (`IEvidenceResolver`) |
| `claim-kind` | `Confirmed` from a producer; `Recommended` in `Claims`; an action that isn't `Recommended`; an `ai` producer claiming anything but Hypothesis or Correlated |

Writing the same `(producer, key)` again rewrites the assessment in place and bumps its `version`. Text is stored and served as text, never as markup.

## Confirmation

A person confirms one claim (Statistical, Correlated or Hypothesis); the confirmation is stored apart from the producer's claims and survives rewrites. The served `claims` list is the confirmed entries first (`kind: "confirmed"`, `confirmedBy`, `confirmedAt`, `from`), then the producer's claims that no confirmation repeats (same text and ref set).

```
GET  /api/v1/tenants/{tenantId}/assessments?target=&subjectId=&from=&to=&cursor=
GET  /api/v1/tenants/{tenantId}/assessments/{id}                      ETag: "<version>"
POST /api/v1/tenants/{tenantId}/assessments/{id}/claims/{index}/confirm
```

The confirm call needs the operator or admin role and `If-Match` with the ETag you read: 428 without it, 412 when the assessment has changed since. It runs under a row lock, so it can't lose a producer's rewrite or the other way round, takes an optional `Idempotency-Key`, and is audited as `assessments.confirm`. Confirming an already confirmed index answers 200 and changes nothing.

## Retention

`Retention:AssessmentsDays` (30 to 3650, default 180) when `Retention:Enabled` is true: assessments are purged by their `at`.
