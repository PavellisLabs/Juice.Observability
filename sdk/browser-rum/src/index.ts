/** Attributes the SDK sets on each item; the Gateway drops every other one and stamps the resource attributes itself. */
export const RumAttributes = {
  Route: 'juice.rum.route',
  Session: 'juice.rum.session.id',
  PageView: 'juice.rum.page_view.id',
  Propagated: 'juice.rum.propagated',
  HttpMethod: 'http.request.method',
  UrlTemplate: 'url.template',
  ServerAddress: 'server.address',
  Status: 'http.response.status_code',
  VitalName: 'juice.rum.vital.name',
  VitalValue: 'juice.rum.vital.value',
  VitalRating: 'juice.rum.vital.rating',
  ErrorKind: 'juice.rum.error.kind',
  ExceptionType: 'exception.type',
  ExceptionMessage: 'exception.message',
  ExceptionStacktrace: 'exception.stacktrace',
} as const;

export const RumEvents = { WebVital: 'juice.rum.web_vital', Error: 'juice.rum.error' } as const;

export type RumVitalName = 'LCP' | 'INP' | 'CLS' | 'FCP' | 'TTFB';
export type RumVitalRating = 'good' | 'needs-improvement' | 'poor';
export type RumErrorKind = 'error' | 'unhandledrejection' | 'resource';
