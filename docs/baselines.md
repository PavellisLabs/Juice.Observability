# Baselines

> **Status: planned (Phase 2a).** Pavellis Observability does not have baselines yet. This page describes the design in `.claude/specs/phase-2a-core-baselines.md`
> (W-53), which the core builds after the 2.0 tag. Nothing here is shipped until the release notes say so; each section repeats what is planned.

A baseline rule learns what is normal for each of its subjects (a service, an environment, a host) and alerts when the value leaves that range. It is statistics, not
machine learning: a median and a median absolute deviation (MAD), computed in the platform, per tenant, with no data leaving it. It uses the same rule,
alert lifecycle, silences and notifications as a rule with a fixed threshold ([extensibility: rules](extensibility-rules.md)).

## The rule kind (planned)

A rule opts in with the `baseline` threshold provider:

```json
"ThresholdSource": { "Provider": "baseline",
  "Settings": { "deviations": 3, "seasonality": "none", "floor": 0.01, "history": 14, "minimumHistory": 7 } }
```

| Setting | Meaning |
|---|---|
| `deviations` | How many spreads away from the centre fires: 1 to 10 |
| `seasonality` | `none` (one range for all hours) or `weekly` (one for each hour of the week) |
| `floor` | The least threshold that can fire, so a low absolute value never pages. For a rule that fires below, the least normal value worth judging |
| `history` | Days learned from: 7 to 28 (at least 14 for `weekly`) |
| `minimumHistory` | Days of history a subject needs before it can fire: 1 to `history` |

- **Templates:** ErrorRate, LatencyP95, ThroughputAbsent (a drop in traffic), HostCpu, HostDisk and MetricThreshold. The direction comes from the template, never from a
  setting: ThroughputAbsent fires below the range, the others above it (MetricThreshold follows its comparison). MetricThreshold needs a `floor`, as its unit is unknown.
- **Window:** fixed at 5 minutes. The rule observes one value per subject per window.
- **Spread:** the effective spread is the larger of the MAD, a small absolute minimum and a small relative minimum for the template, so a flat series does not fire on jitter.
- **Threshold:** for a rule that fires above, `max(centre + deviations x spread, floor)`; recovery is one spread inside it. Below, the mirror image, and a subject whose normal is under the floor is not judged.
- **Limit:** at most 100 enabled baseline rules per tenant (`Baselines:MaxRules`, 1 to 200), and 1,000 subjects per rule. Over the limit, the API and the config provisioner refuse the rule.
- **Severity** stays Warning unless the rule sets it. Settings the rule kind does not know are refused.

## Learning

- **History and the first alert.** On creation the worker backfills from the telemetry the platform already holds, oldest first, up to `history`. One new rule is ready in about
  two hours, and fifty new ones at once in about two days, because backfill shares a per-pass budget. A subject fires only after `minimumHistory` days.
- **Minimum samples.** A subject with too few values in the window (below the rule's `MinimumSamples`, or no value) is stored as no data and never learned, so a 1-of-1 error
  does not move the median. A weekly hour is ready at 8 samples of the 12 a week gives it; with fewer, that hour is silent.
- **Firing windows are left out.** The time an alert for the rule was firing (up to 24 hours per alert) is not learned, so an outage does not become normal. A shift that lasts
  longer than 24 hours is learned.
- **Seasonality.** With `weekly`, the bucket is the hour of the week, Monday 00:00 first, in `Platform:TimeZone` (an IANA id, default `UTC`). Changing the zone re-buckets the stored
  samples without relearning. Around a daylight saving change a skipped local hour has no samples that week and a repeated one has two.
- **Edits.** Changing the template, scope, metric, window or `MinimumSamples` resets what was learned (and closes the rule's open alerts, as any scope edit does).
  Changing `deviations`, `floor`, `seasonality` or `history` does not.
- **Stale baselines go quiet.** If the worker has not refreshed a subject for three intervals, the subject has no data (silent), and the rule shows when it was computed.

## The worker (planned)

`baselines` is a leased background worker in the core, so with several replicas one runs it.

| Setting | Default | Meaning |
|---|---|---|
| `Baselines:Enabled` | `true` | |
| `Baselines:Interval` | `01:00:00` | How often it recomputes (1 minute to 1 hour) |
| `Baselines:WindowsPerPass` | `2000` | The most 5-minute windows it reads from ClickHouse in one pass, shared between rules that are behind |
| `Baselines:MaxRules` | `100` | The cap above |
| `Platform:TimeZone` | `UTC` | The zone of the weekly buckets; validated at start |

Each pass reads the new windows (one query at a time, through the same tenant-bound SQL the rule uses), stores them in PostgreSQL, computes the median and MAD per bucket,
and removes what rules that no longer use `baseline` left behind. If ClickHouse or PostgreSQL fails, the pass fails and picks up from where it was. The migration adds three tables
(`rule_baseline_cursors`, `rule_baseline_samples`, `rule_baselines`), each keyed by tenant. Cost at 50 rules is in [scale tests](scale-tests.md#baseline-rules-scenario-phase-2a).

## Reads (planned)

- **`GET /api/v1/tenants/{tenant}/baselines`** with `serviceId` and `environment`, or `resourceId`, and optionally `rule`, `from` and `to` (viewer role). It returns the band (centre,
  lower and upper limit per 5 minutes) for each baseline rule covering the subject, with the rule, template, deviations, floor, direction and time zone. The window defaults to 6 hours
  and is at most 7 days. The Console draws it behind the metric.
- **The rule** (`GET .../rules`) gains `baseline`: subjects, how many are ready, the fewest learned days, the minimum, when it was computed, the alerts fired in the last 7 days and a
  false-positive share.
- **False-positive share.** Of the rule's alerts fired in the last 7 days, the share that resolved within 15 minutes and were never acknowledged; empty below 5 fired alerts. It is
  a signal for tuning `deviations` and `floor`, not a label.

There is no public extensibility interface for baselines. A module that needs the reads (Pro's model-based features) gets a seam when that module is built.

## Alerts and notifications (planned)

- A baseline alert is an ordinary alert: Pending, Firing, Resolved, acknowledgement, deduplication, cooldown, incidents and silences all work as for a fixed rule. The rule raises no other record.
- Its evidence carries the usual `value`, `samples`, `threshold`, `recoveryThreshold` and `thresholdSource=baseline`, and also `centre`, `spread`, `deviations` (`k`), `floor`, `direction`,
  `seasonality`, `bucket`, `timeZone`, `history`, `baselineSamples` and `baselineComputedAt`. The snapshot is self-contained, so the alert still explains itself after the range moves.
- The alert's explanation says in a sentence how far the value was from normal. Email and the Console inbox carry it (at most 600 characters) in the firing and the resolved message.
  It describes the alert's evaluation when the notification is handled: normally in the same minute, later if the outbox is delayed.
- **Limit:** webhook bodies and Pro's Slack and Teams messages do not show the explanation, so they show no normal range. Issues are filed for both.
- A rule edit that changes the provider (fixed to baseline or back), or a baseline rule's window or `MinimumSamples`, closes its open alerts with `rule_changed`.
- A save from a 2.0 Console editor, which does not send `thresholdSource`, keeps the stored source; sending `"thresholdSource": null` switches the rule to fixed.

## Not in the core

Baselines in the core are median and MAD. Model-based forecasting, anomaly detection and verdicts belong to the private modules ([public core](public-core.md)).
