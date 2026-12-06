import { logSeverityName } from '../../projects/juice-js/observability/src/lib/shared/telemetry';

// #212: pino's `error` and .NET's `Error` (and `Information`, `warn`…) read as one word, the OTel range's name.
describe('#212: log severity in one form', () => {
  it('names each OTel range by the Severity filter\'s words; a record with no number keeps its text', () => {
    expect([1, 5, 9, 10, 13, 17, 20, 21, 24].map(n => logSeverityName(n, 'x'))).toEqual(['Trace', 'Debug', 'Info', 'Info', 'Warn', 'Error', 'Error', 'Fatal', 'Fatal']);
    expect(logSeverityName(17, 'error')).toBe(logSeverityName(17, 'Error'));
    expect(logSeverityName(0, 'notice')).toBe('notice');
    expect(logSeverityName(0, '')).toBe('—');
  });
});
