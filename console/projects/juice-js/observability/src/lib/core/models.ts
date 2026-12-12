// The Juice API's contracts, as the Console uses them (docs: Console requirements §3). Domain concepts only: no
// storage names.

export interface Page<T> { items: T[]; nextCursor: string | null; }
export interface TelemetryPage<T> { items: T[]; truncated: boolean; nextCursor?: string | null; }

/** `canOperate`: the user is an operator or admin, who sees the platform panel (Phase 11 R8). */
export interface Tenant { id: string; key: string; displayName: string; canOperate?: boolean; }
export interface DeploymentEnvironment { id: string; key: string; type: string; firstSeen: string; lastSeen: string; }
/** `services`: in use; `retiredServices`: retired after Discovery:ServiceRetireAfter without telemetry. */
export interface Application { id: string; key: string; displayName: string; services: number; retiredServices: number; firstSeen: string; lastSeen: string; }
/** `retiredAt`: when discovery retired the service (null in use, and for infrastructure). `signalPacks`: the signal packs a service has been seen sending. */
export interface ResourceSummary { id: string; type: string; key: string; displayName: string; firstSeen: string; lastSeen: string; retiredAt: string | null; signalPacks: string[] | null; }

export type HealthState = 'Healthy' | 'Degraded' | 'Unhealthy' | 'Critical' | 'Offline' | 'Unknown';
/** Health states, worst first: how Services orders services and picks one's worst state across environments. */
export const HEALTH_SEVERITY: readonly HealthState[] = ['Critical', 'Unhealthy', 'Degraded', 'Offline', 'Unknown', 'Healthy'];

export interface Health {
  subjectType: string; subjectId: string; subjectName: string; environment: string | null; state: HealthState;
  reasons: string[]; policyVersion: string; evaluatedAt: string; evidenceFrom: string; evidenceTo: string;
  lastEvidenceAt: string | null; since: string; stale: boolean;
}

export interface Instance {
  id: string; environment: string; instanceKey: string; keySource: string; serviceVersion: string | null; state: string;
  hostResourceId: string | null; firstSeen: string; lastSeen: string; health: HealthState | null;
  /** A Prometheus scrape target no process was matched to; `scrapeTarget`: the scrape linked to this process (#253). */
  scraped?: boolean; scrapeTarget?: string | null;
}

export interface IntegrationLink { integration: string; title: string; url: string; }

export interface ResourceDetail {
  id: string; type: string; key: string; displayName: string; firstSeen: string; lastSeen: string;
  namespace: string | null; name: string | null; applicationId: string | null; attributes: Record<string, string>;
  instances: Instance[]; instancesTruncated: boolean; health: Health[]; links: IntegrationLink[]; retiredAt: string | null; signalPacks: string[] | null;
}

export interface TopologyNode { id: string; type: string; displayName: string; health: HealthState | null; }
export interface TopologyEdge {
  id: string; source: string; target: string; relation: string; confidence: string; evidenceSource: string;
  spanCount: number; firstSeen: string; lastSeen: string;
}
/** An edge an integration plugin reported (integration core I2): always `declared`, never a trace edge; drawn apart from `edges`. */
export interface IntegrationEdge {
  id: string; source: string; target: string; relation: string; confidence: 'declared'; evidenceSource: string;
  instanceId: string; integration: string; evidence: string; firstSeen: string; lastSeen: string;
}
export interface Topology {
  environment: string | null; nodes: TopologyNode[]; edges: TopologyEdge[]; truncated: boolean;
  /** Absent when no integration reported an edge, so the JSON of a deployment without integrations is unchanged. */
  integration?: { edges: IntegrationEdge[]; truncated: boolean } | null;
}

export interface Alert {
  id: string; rule: string; subjectKey: string; subjectType: string; subjectId: string | null; environment: string | null;
  severity: string; state: string; breachStartedAt: string | null; firedAt: string | null; resolvedAt: string | null;
  lastEvaluatedAt: string; lastValue: number | null; noData: boolean; acknowledgedAt: string | null; acknowledgedBy: string | null;
  /** An open alert whose notifications a silence holds: when that hold ends (the list only). Absent from an older API. */
  heldUntil?: string | null;
}
export interface AlertTransition { from: string | null; to: string; at: string; value: number | null; reason: string; }
export interface AlertDetail {
  alert: Alert; evidence: Record<string, string>; acknowledgeComment: string | null; history: AlertTransition[];
  subjectHealth: Health[]; links: IntegrationLink[];
  /** Why it fired and when it resolves, from the API. Absent from an older API. */
  explanation?: Explanation | null;
}
export interface Explanation { why: string; resolves: string; }
/** A signal pack the deployment reads (`GET /api/v1/signal-packs`): telemetry only services built on one framework send. */
export interface SignalPack {
  name: string; version: number; enabled: boolean; ruleTemplates: string[]; features: string[]; metrics: string[]; attributes: string[]; scopes: string[];
}
export interface Rule {
  key: string; name: string; template: string; severity: string; enabled: boolean;
  definition: Record<string, unknown>; loadedAt: string; managedBy: string; etag: string;
  /** Why the rule can never observe the service it names: it reads a signal pack the service has never sent. */
  quiet?: string | null;
  /** False when nothing on this site runs the rule's template (no registry entry, no module's alert source): never evaluated, open alerts held. Absent from an older API. */
  templateInstalled?: boolean;
  /** When the rule fires and resolves, in a sentence. Absent from an older API. */
  condition?: Explanation | null;
  /** What a baseline rule learned (W-53); null for a fixed rule, absent from an older API. */
  baseline?: RuleBaseline | null;
}
/** A baseline rule's learning: subjects and those ready, the fewest days learned of those it needs, when it last computed (stale past the provider's cut-off). */
export interface RuleBaseline {
  subjects: number; ready: number; learnedDays: number; minimumDays: number; computedAt: string | null; stale: boolean;
  firedLast7Days: number; falsePositiveShare: number | null;
}
/** A baseline rule's normal range over a subject (`GET /baselines`): a point every 5 minutes, null where there is too little history. */
export interface BaselineBand {
  ruleKey: string; template: string; subjectKey: string; state: 'Ready' | 'Learning' | 'Insufficient'; seasonality: string; timeZone: string;
  deviations: number; floor: number; firesAbove: boolean; learnedDays: number; minimumDays: number;
  points: { at: string; centre: number | null; lower: number | null; upper: number | null }[];
}
/** A run of deployments of one service to one environment's version (`GET /releases`, Phase 3a). */
export interface Release {
  id: string; serviceId: string; environment: string; fromVersion: string | null; toVersion: string; startedAt: string; completedAt: string | null;
  instancesOnNew: number; instancesTotal: number; state: 'rolling' | 'complete' | 'rolled-back' | 'stalled';
}

export interface Silence {
  id: string; kind: string; comment: string; ruleKeys: string[]; service: string | null; environment: string | null; host: string | null; maximumSeverity: string | null; allAlerts: boolean;
  startsAt: string; endsAt: string; repeatWeekly: boolean; active: boolean; createdBy: string; createdAt: string; cancelledAt: string | null; cancelledBy: string | null; held: number;
}
export interface IncidentSummary { id: string; title: string; severity: string; state: string; createdBy: string; createdAt: string; updatedAt: string; resolvedAt: string | null; }
export interface IncidentEvent { at: string; actor: string; type: string; from: string | null; to: string | null; text: string | null; alertId: string | null; }
export interface IncidentDetail { incident: IncidentSummary; alerts: Alert[]; events: IncidentEvent[]; openAlerts: number; }

/** The Overview's aggregates (`GET /overview`, 2.2; docs/overview.md). */
export interface OverviewSummary {
  at: string;
  /** Always 24 UTC hours, oldest first; the last is the current, partial hour. */
  alertsPerHour: { hour: string; fired: number; critical: number }[];
  /** `items`: at most 20, most severe then oldest. */
  incidents: { open: number; items: OpenIncident[]; truncated: boolean };
  /** `ratio` is null under an hour of known health. */
  uptime: { ratio: number | null; from: string; to: string; services: number; knownSeconds: number };
}
export interface OpenIncident { id: string; title: string; severity: string; state: string; createdAt: string; assigneeName: string | null; serviceIds: string[]; }
export interface AlertNotifications {
  /** `alert:{id}`: deliveries and escalation state are on the Notifications correlation page for it. */
  correlationKey: string; silences: Silence[]; incidents: IncidentSummary[];
}

export interface TraceSummary {
  traceId: string; startedAt: string; durationMs: number; rootService: string; rootOperation: string;
  environment: string | null; rootInstance: string | null; rootHost: string | null; spanCount: number; errorCount: number;
  services: string[];
  rootPath: string | null;
  /** The root span's HTTP status code, when it has one (#263). */
  rootStatusCode?: number | null;
}
export interface SpanEvent { name: string; at: string; attributes: Record<string, string>; }
export interface SpanTarget { kind: 'service' | 'resource'; id: string; name: string; }
export interface Span {
  spanId: string; parentSpanId: string | null; serviceId: string | null; service: string; environment: string | null; instance: string | null;
  host: string | null; name: string; kind: string; startedAt: string; durationMs: number; status: string;
  statusMessage: string | null; scope: string | null; scopeVersion: string | null; attributes: Record<string, string>;
  events: SpanEvent[]; links: { traceId: string; spanId: string }[]; target: SpanTarget | null; instanceId: string | null;
}
export interface Trace { traceId: string; spans: Span[]; truncated: boolean; }

/** What a trace shows, found by fixed rules (trace findings, Layer 1, #267). Each finding points at its spans or log lines. */
export interface TraceFindings {
  traceId: string;
  summary: { rootService: string | null; rootName: string | null; status: string | null; durationMs: number | null;
             usualMs: number | null; usualScope: 'route' | 'all-routes' | null; spans: number; services: number; logs: number };
  /** Ordered: error, warning, info. */
  findings: TraceFinding[];
}
export type FindingKind = 'time' | 'slow' | 'gap' | 'cold-start' | 'opaque' | 'error-origin' | 'call-failed' | 'hidden-failure'
  | 'log' | 'secret' | 'not-sampled' | 'spans-missing' | 'telemetry';
export interface TraceFinding { kind: FindingKind; severity: 'info' | 'warning' | 'error'; text: string; evidence: FindingEvidence[]; }
export type FindingEvidence = { span: string } | { log: { timestamp: string; spanId: string | null } };

export interface LogRecord {
  timestamp: string; severity: string; severityNumber: number; service: string; environment: string | null;
  instance: string | null; body: string; bodyTruncated: boolean; traceId: string | null; spanId: string | null;
  attributes: Record<string, string>;
  /** False when the app's sampler dropped the request (trace flags without the sampled bit): it has no spans. Null when unknown. */
  sampled?: boolean | null;
}

/** request: a Server span; message: a processed message (Consumer, Juice outbox `deliver`); background: any other root (polls, SQL, jobs). */
export interface Operation {
  name: string; kind: string; count: number; requestsPerSecond: number; errorRate: number;
  p50Ms: number; p95Ms: number; p99Ms: number; lastSeen: string; group: 'request' | 'message' | 'background';
}

export interface MetricInfo { name: string; type: string; unit: string; description: string; /** Sums only: true for a monotonic sum (a counter), false for an up-down counter. */ monotonic?: boolean | null; }
/** One evaluation of a rule's preview: the value (null for no data) and what the lifecycle made of it. */
export interface PreviewPoint { at: string; value: number | null; condition: 'Breach' | 'Band' | 'Recovered' | 'NoData' | string; }
export interface PreviewSubject {
  subjectKey: string; subjectType: string; breaches: number; noData: number; wouldOpen: number; wouldFire: number; firstFiredAt: string | null;
  last: number | null; min: number | null; max: number | null; lastDetail: Record<string, string> | null; points: PreviewPoint[];
}
/** What a draft rule would have done over the last 24 hours: a dry evaluation. `step` is a TimeSpan, so the result is approximate. */
export interface RulePreview {
  from: string; to: string; step: string; points: number; pointsEvaluated: number; complete: boolean; cut: string | null; quiet: string | null; unit: string | null;
  definition: Record<string, unknown>; subjects: PreviewSubject[]; subjectsTruncated: boolean;
}
export interface Point { at: string; value: number | null; }
export interface Series { name: string; type: string; unit: string; aggregation: string; stepSeconds: number; points: Point[]; }
export interface ServiceStatsPoint { at: string; requestsPerSecond: number; messagesPerSecond: number; errorRate: number; p95Ms: number | null; }
export interface ServiceStats { stepSeconds: number; points: ServiceStatsPoint[]; }

export interface TimelineEntry { at: string; type: 'change' | 'health' | 'alert'; title: string; detail: string | null; state: string | null; id: string | null; serviceId: string | null; environment: string | null; }
export interface Timeline { from: string; to: string; entries: TimelineEntry[]; truncated: boolean; }
export interface CorrelationReason { code: string; text: string; points: number; }
export interface CorrelatedItem { type: string; id: string; at: string; title: string; detail: string | null; kind: string | null; scope: string; score: number; reasons: CorrelationReason[]; }
/** What happened near an alert: correlation, never a proven cause. */
export interface Related { relation: string; note: string; breachStartedAt: string; items: CorrelatedItem[]; }

export interface DependencyStats { dependencyId: string; count: number; errorRate: number; p95Ms?: number | null; }
export interface DependencyStatsPage { items: DependencyStats[]; truncated: boolean; }

export interface DependencyEvidence {
  dependencyId: string; relation: string; confidence: string; count: number; errorRate: number; p95Ms: number | null;
  lastSeen: string | null; slowestTraces: string[]; errorTraces: string[];
}

export interface SearchHit { kind: 'trace' | 'span' | 'service'; id: string; title: string; traceId: string | null; }

/** `ok`, `warn` or `bad` (green, amber, red) against the scale steps' lines; `unknown` without a figure (Phase 11 R8). */
export type PlatformLevel = 'ok' | 'warn' | 'bad' | 'unknown';

/** The Overview's platform panel (`/api/v1/platform/overview`, operators and admins; Phase 11 R8). The capacity view is the capacity module's. */
export interface PlatformOverview {
  /** When the status was judged (the request's time); sampledAt: when the replica's last sample was taken, null before the first. */
  at: string; sampledAt: string | null; status: 'ok' | 'degraded';
  workers: { name: string; state: string; level: PlatformLevel; lastPassEndedAt: string | null; intervalSeconds: number; passSeconds: number | null; utilisation: number | null }[];
  backlogs: { name: string; state: string; level: PlatformLevel; ageSeconds: number | null; lineSeconds: number }[];
  /** Null without the Collector's metrics page (Telemetry:CollectorMetricsUrl) or a fresh sample. */
  ingestion: {
    signals: { name: string; acceptedPerSecond: number | null; refusedPerSecond: number | null; droppedPerSecond: number | null; refused: number; dropped: number; level: PlatformLevel }[];
    queues: { exporter: string; size: number; capacity: number; fill: number; level: PlatformLevel }[];
  } | null;
  clickHouse: {
    cores: number | null; coresAvailable: number | null; cpuLevel: PlatformLevel; runningQueries: number; insertsInFlight: number | null;
    insertP95Seconds: number | null; insertLevel: PlatformLevel; reads: { name: string; count: number; p95Seconds: number; level: PlatformLevel }[];
  } | null;
  disk: {
    used: number; free: number; total: number; bytesPerDay: number | null; needAtRetention: number | null; daysUntilFull: number | null; estimated: boolean;
    level: PlatformLevel; tables: { name: string; bytes: number; bytesPerDay: number | null; retentionDays: number | null; needAtRetention: number | null }[];
  } | null;
}

// ─── Modules (core 2.0 M3, E7) ────────────────────────────────────────────────────────────────────────────────────────

/** A route a module's Console manifest declares (`GET /api/v1/modules`): relative, `:name` segments are parameters. */
export interface ConsoleRouteDto { path: string; policy: string | null }
/** `group`: absent for the top level of the menu, else `explore`, `automation` or `configure`. */
export interface ConsoleMenuEntryDto { key: string; label: string; route: string; icon: string | null; policy: string | null; order: number; group?: string | null }
export interface ConsoleManifestDto { package: string; routes: ConsoleRouteDto[]; menu: ConsoleMenuEntryDto[] }
/** What the server says a module is: data only. It never names code to load (W-11): the Console's own build holds the libraries. */
export interface ServerModule { name: string; displayName: string; version?: string; kind: string; supportedCore?: string; console: ConsoleManifestDto | null; capabilities?: ServerCapability[] }
/** What a module can do right now (core 2.1). `state`: available, degraded or unavailable; `reason`: config, licence, policy, provider or dependency. A server older than 2.1 sends none. */
export interface ServerCapability { key: string; enabled: boolean; state: string; reason?: string | null }
export interface ModulesResponse { coreVersion?: string; items: ServerModule[] }

// ─── Assessments (core 2.1) ───────────────────────────────────────────────────────────────────────────────────────────

export interface EvidenceRefDto { kind: string; id: string }
/** `kind`: observed, statistical, correlated, hypothesis, confirmed or recommended. A confirmed claim says who confirmed it and the kind it had (`from`). */
export interface AssessmentClaimDto {
  kind: string; text: string; evidence: EvidenceRefDto[]; confidence?: number | null; gap?: string | null;
  confirmedBy?: string | null; confirmedAt?: string | null; from?: string | null;
}
export interface AssessmentDto {
  id: string; key: string; producer: string; producerKind: string; producerVersion: string; target: string; subjectId: string; at: string;
  finding: string; impact?: string | null; confidenceLevel: string; confidenceBasis: string;
  claims: AssessmentClaimDto[]; actions: AssessmentClaimDto[]; verification: string[]; version: number; recordedAt: string;
}

// ─── Evidence sections (core 2.0 M3, E9) ──────────────────────────────────────────────────────────────────────────────

/** `route` is relative to the Console's base path and is a link only when it matches a route of an installed module's manifest. */
export interface EvidenceLink { route: string; query?: Record<string, string> | null }
export interface EvidenceItem { label: string; value?: string | null; at?: string | null; link?: EvidenceLink | null; severity?: string | null }
/** `state` is ok, or failed, timeout or invalid: then the page shows a generic line, whatever else came with it. */
export interface EvidenceSectionDto {
  key: string; module: string; state: string; title?: string | null; note?: string | null; truncated: boolean; items: EvidenceItem[];
}
export interface EvidenceSectionsDto { items: EvidenceSectionDto[] }

/** A release's before/after comparison (`GET /releases/{id}/comparison`, phase-2b-api-comparison §3): measured around the release, never a verdict. */
export interface ReleaseComparison {
  release: EvidenceRefDto;
  window: ComparisonWindow;
  state: 'waiting-half' | 'stalled' | 'rolled-back' | 'superseded' | 'open' | 'closed';
  halfAt: string | null;
  afterScope: 'new-version' | 'all-instances';
  before: WindowSpan;
  after: WindowSpan | null;
  finalAt: string | null;
  overlaps: { window: 'before' | 'after'; releaseId: string; toVersion: string; startedAt: string; completedAt: string | null }[];
  rows: ComparisonRow[];
  dependenciesTruncated: boolean;
}
export type ComparisonWindow = '15m' | '30m' | '1h' | '6h';
export interface WindowSpan { from: string; to: string }
export interface ComparisonRow {
  signal: 'errorRate' | 'latencyP95' | 'throughput';
  subject: { kind: 'service' | 'dependency'; id: string; name: string };
  unit: 'ratio' | 'ms' | '{request}/min';
  before: ComparisonMeasure | null;
  after: ComparisonMeasure | null;
  minimumSamples: number;
  state: 'ready' | 'insufficient' | 'pending' | 'no-data';
}
export interface ComparisonMeasure { value: number; samples: number; ref: EvidenceRefDto }
