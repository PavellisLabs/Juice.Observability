# Baselines

> **Status: core 2.1.** Baselines ship in Pavellis Observability core 2.1, with the rule kind, the `baselines` worker, the band read and the rule's learning summary.
> They are off for a rule until the rule opts in; a rule with a fixed threshold is unchanged.

A baseline rule learns what is normal for each of its subjects (a service, an environment, a host) and alerts when the value leaves that range. It is statistics, not
machine learning: a median and a median absolute deviation (MAD), computed in the platform, per tenant, with no data leaving it. It uses the same rule,
alert lifecycle, silences and notifications as a rule with a fixed threshold ([extensibility: rules](extensibility-rules.md)).

## The rule kind

A rule opts in with the `baseline` threshold provider. In the rules API the body is camelCase; every setting is optional:

```json
"thresholdSource": { "provider": "baseline",
  "settings": { "deviations": 3, "seasonality": "none", "floor": 0.01, "history": 14, "minimumHistory": 7 } }
```

The API body must be camelCase: it looks up `template` and `threshold` by exact name, so `Template` and `Threshold` are refused as missing. PascalCase (`ThresholdSource`, `Provider`,
`Settings`) is for the configuration file only. Inside `settings` the names are exact
(`deviations`, `seasonality`, `floor`, `history`, `minimumHistory`), and so are the values `baseline`, `none` and `weekly`. A setting that is not one of these five is refused, and so
is a value out of its range; the rule is not saved.

| Setting | Default | Meaning |
|---|---|---|
| `deviations` | `3` | How many spreads away from the centre fires: a number from 1 to 10 |
| `seasonality` | `none` | `none` (one range for all hours) or `weekly` (one for each hour of the week) |
| `floor` | the template's (below) | The least threshold that can fire, so a low absolute value never pages: a finite number, at least 0. For a rule that fires below, the least normal value worth judging |
| `history` | `14` | Days learned from: a whole number from 7 to 28 |
| `minimumHistory` | `7` | Days of history a subject needs before it can fire: a whole number from 1 to `history` |

- **Weekly needs 14 days.** `"seasonality": "weekly"` with a `history` under 14 is refused: "weekly seasonality needs a history of at least 14 days".
- **Templates:** ErrorRate, LatencyP95, ThroughputAbsent (a drop in traffic), HostCpu, HostDisk and MetricThreshold. Any other template is refused. The direction comes from the
  template, never from a setting: ThroughputAbsent fires below the range, the others above it (MetricThreshold follows its `Comparison`).
- **Floors.** The default floor is ErrorRate 0.01, LatencyP95 100 (ms), ThroughputAbsent 50 (requests per window), HostCpu 0.5 and HostDisk 0.7. MetricThreshold has no default, as its
  unit is unknown: its rule must give a `floor`.
- **Threshold and RecoveryThreshold are still required.** The rules API asks for `threshold`, and the template checks the numbers as for a fixed rule (LatencyP95 wants positive ones, for
  example). A baseline rule never uses them.
- **Window:** fixed at 5 minutes (`00:05:00`); another window is refused. The rule observes one value per subject per window.
- **Spread:** the effective spread is the larger of the MAD times 1.4826 (what makes it estimate a standard deviation), a small absolute minimum and a small relative minimum
  (a share of the centre) for the template, so a flat series does not fire on jitter.
- **Threshold:** for a rule that fires above, `max(centre + deviations x spread, floor)`; recovery is one spread inside it. Below, `max(0, centre - deviations x spread)`, and a
  subject whose centre is under the floor is not judged.
- **Limit:** at most 100 enabled baseline rules per tenant (`Baselines:MaxRules`, 1 to 200), and 1,000 subjects per rule (a further subject stays learning, and the log says so once).
  A disabled rule does not count. The API answers a create, an enable or a switch to `baseline` over the limit with `409` and the title "Too many baseline rules" (the detail:
  "a tenant has at most 100 enabled baseline rules (Baselines:MaxRules): each one learns from its telemetry every pass"); a save of a rule that is already counted always fits. A rules
  file that would make more stops the start with the same sentence.
- **Severity** stays Warning unless the rule sets it.

## Learning

- **History and the first alert.** On creation the worker backfills from the telemetry the platform already holds, oldest first, up to `history`. One new rule is ready in about
  two hours, fifty new ones at once in about two days and a hundred in about four, because backfill shares a per-pass budget. A subject fires only after `minimumHistory` days.
- **Minimum samples.** A subject with too few values in the window (below the rule's `MinimumSamples`, or no value) is stored as no data and never learned, so a 1-of-1 error
  does not move the median. A bucket is ready at a day of values (288) without seasonality, and at 8 of the 12 a week gives an hour with `weekly`; with fewer, it is silent.
- **Firing windows are left out.** The time an alert for the rule was firing (from 5 minutes before its breach began, up to 24 hours per alert) is not learned, so an outage does
  not become normal. A shift that lasts longer than 24 hours is learned.
- **Seasonality.** With `weekly`, the bucket is the hour of the week, Monday 00:00 first, in `Platform:TimeZone` (an IANA id, default `UTC`). Samples are stored in UTC, so changing the
  zone re-buckets them at the next pass without relearning. Around a daylight saving change a skipped local hour has no samples that week and a repeated one has two.
- **Edits.** Changing the template, scope (`Service`, `Environment`, `Host`), metric, window or `MinimumSamples` resets what was learned. Changing `deviations`, `floor`,
  `seasonality` or `history` does not. The rule's open alerts are closed (reason `rule_changed`) when the template, scope or metric changes, when the provider changes (below), and when a
  baseline rule's window or `MinimumSamples` changes.
- **Stale baselines go quiet.** A row not recomputed for three intervals (`3 x Baselines:Interval`, 3 hours by default) is stale: its subject has no data (silent), the band has no
  points for it, and the rule's `baseline` read says `stale`.

## The worker

`baselines` is a leased background worker in the core, so with several replicas one runs it.

| Setting | Default | Meaning |
|---|---|---|
| `Baselines:Enabled` | `true` | |
| `Baselines:Interval` | `01:00:00` | How often it samples and recomputes (1 minute to 1 hour) |
| `Baselines:WindowsPerPass` | `2000` | The most 5-minute windows it reads from ClickHouse in one pass, shared between rules that are behind (at least 100) |
| `Baselines:MaxRules` | `100` | The cap above (1 to 200) |
| `Platform:TimeZone` | `UTC` | The zone of the weekly buckets; validated at start |

Each pass reads the new windows (one query at a time, through the same tenant-bound SQL the rule uses), stores them in PostgreSQL, computes the median and MAD per bucket,
and removes what rules that no longer use `baseline` left behind; a disabled rule keeps its rows. If ClickHouse or PostgreSQL fails, the pass fails and picks up from where it was.
The migration `RuleBaselines` adds three tables (`rule_baseline_cursors`, `rule_baseline_samples`, `rule_baselines`), each keyed by tenant. With `Database:Migrate=false`
and the migration not applied, the host does not start while `Baselines:Enabled` is true. Cost at 100 rules is in [scale tests](scale-tests.md#baseline-rules-scenario-phase-2a).

## Reads

- **`GET /api/v1/tenants/{tenant}/baselines`** (viewer role) with `serviceId` and `environment` (at most 128 characters), or `resourceId` (a host), and optionally `rule`, `from` and `to`. It
  returns `{ "items": [...] }`, one band for each enabled baseline rule that has learned the subject (or only `rule`). A band has `ruleKey`, `template`, `subjectKey`, `state`
  (`Ready`, `Learning` for less history than `minimumDays`, or `Insufficient`), `seasonality`, `timeZone`, `deviations`, `floor`, `firesAbove`, `learnedDays`, `minimumDays` and
  `points`: one every 5 minutes with `at`, `centre`, `lower` and `upper`, all three numbers null where the subject has no ready range (not enough samples, or stale). `to` defaults to now,
  `from` to 6 hours before it, and they are at most 7 days apart; otherwise the answer is `400`. A service, host or rule that is not the tenant's is `404`. The Console draws it behind the metric.
- **The rule** (`GET .../rules`) gains `baseline` for a baseline rule: `subjects`, `ready` (how many), `learnedDays` (the fewest), `minimumDays`, `computedAt`, `stale`,
  `firedLast7Days` and `falsePositiveShare`. It reads only what the rule's current definition learned.
- **False-positive share.** Of the rule's alerts fired in the last 7 days, the share (0 to 1) that resolved within 15 minutes, by a measured recovery (reason `recovered`: a rule
  disabled or changed closes alerts too, and those do not count), and were never acknowledged. It is null below 5 fired alerts. It is a signal for tuning `deviations` and `floor`, not a label.

There is no public extensibility interface for baselines. A module that needs the reads (Pro's model-based features) gets a seam when that module is built.

## Alerts and notifications

- A baseline alert is an ordinary alert: Pending, Firing, Resolved, acknowledgement, deduplication, cooldown, incidents and silences all work as for a fixed rule. The rule raises no other record.
- Its evidence carries the usual `value`, `samples`, `threshold`, `recoveryThreshold` and `thresholdSource=baseline`, and also `centre`, `spread`, `k` (the deviations), `floor`, `direction`
  (`above` or `below`), `seasonality`, `bucket` (`all`, or such as `Tue 14:00`), `timeZone`, `history` (the days learned, not the setting), `baselineSamples` and `baselineComputedAt`.
  The snapshot is self-contained, so the alert still explains itself after the range moves.
- The alert's explanation says in a sentence how far the value was from normal. Email and the Console inbox carry it (cut at 600 characters) in the firing and the resolved message.
  It describes the alert's evaluation when the notification is handled: normally in the same minute, later if the outbox is delayed.
- **Limit:** webhook bodies and Pro's Slack and Teams messages do not show the explanation, so they show no normal range. Issues are filed for both.
- A rule edit that changes the provider (fixed to baseline or back), or a baseline rule's window or `MinimumSamples`, closes its open alerts with `rule_changed`.
- A save from a 2.0 Console editor, which does not send `thresholdSource`, keeps the stored source; sending `"thresholdSource": null` switches the rule to fixed.

## Not in the core

Baselines in the core are median and MAD. Model-based forecasting, anomaly detection and verdicts belong to the private modules ([public core](public-core.md)).
