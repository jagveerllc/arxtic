import { metrics } from '@opentelemetry/api';
import { MeterProvider, MetricReader, type MetricData } from '@opentelemetry/sdk-metrics';
import { afterEach, describe, expect, it } from 'vitest';
import { loadSettings } from '../../src/settings.js';
import { CollabMetrics, METER_NAME, startTelemetry, type CollabGauges } from '../../src/telemetry.js';

const base = {
  Collab__TokenSecret: 'token-secret-0123456789abcdefghijklmnopqr',
  Collab__InternalSecret: 'internal-secret-0123456789abcdefghijklmn',
  ConnectionStrings__Database: 'Host=postgres;Database=arxtic;Username=arxtic;Password=secret',
};

/** Collects on demand, as the periodic reader does every minute. */
class TestReader extends MetricReader {
  protected override async onForceFlush(): Promise<void> {}
  protected override async onShutdown(): Promise<void> {}
}

async function collected(reader: TestReader): Promise<Map<string, MetricData>> {
  const { resourceMetrics } = await reader.collect();
  const all = resourceMetrics.scopeMetrics.filter((s) => s.scope.name === METER_NAME).flatMap((s) => s.metrics);
  return new Map(all.map((m) => [m.descriptor.name, m]));
}

const points = (metric: MetricData | undefined) =>
  (metric?.dataPoints ?? []).map((p) => ({ attributes: p.attributes, value: p.value as unknown }));

describe('Telemetry settings', () => {
  it('are off without an endpoint, and take the API’s keys and rules', () => {
    expect(loadSettings(base).telemetry).toEqual({ endpoint: null, protocol: 'Grpc', serviceName: 'arxtic-collab' });
    expect(
      loadSettings({
        ...base,
        Telemetry__OtlpEndpoint: ' http://otel-collector:4318 ',
        Telemetry__OtlpProtocol: 'httpprotobuf',
        Telemetry__ServiceName: 'collab-eu',
      }).telemetry,
    ).toEqual({ endpoint: 'http://otel-collector:4318', protocol: 'HttpProtobuf', serviceName: 'collab-eu' });
  });

  it.each([
    ['otel-collector:4317', 'Telemetry:OtlpEndpoint must be an absolute http or https URL'],
    ['ftp://otel-collector:4317', 'Telemetry:OtlpEndpoint must be an absolute http or https URL'],
    ['http://user:key@otel-collector:4317', 'without credentials'],
  ])('refuses the endpoint %s', (endpoint, message) => {
    expect(() => loadSettings({ ...base, Telemetry__OtlpEndpoint: endpoint })).toThrow(message);
  });

  it('refuses another protocol, and a service name over 100 characters', () => {
    expect(() => loadSettings({ ...base, Telemetry__OtlpProtocol: 'HttpJson' })).toThrow(
      "Telemetry:OtlpProtocol must be Grpc or HttpProtobuf, not 'HttpJson'.",
    );
    expect(() => loadSettings({ ...base, Telemetry__ServiceName: 'x'.repeat(101) })).toThrow('at most 100 characters');
  });
});

describe('CollabMetrics', () => {
  afterEach(() => metrics.disable());

  it('counts stores by outcome with their duration, and closes by the reason the client was given', async () => {
    const reader = new TestReader();
    const instruments = new CollabMetrics(new MeterProvider({ readers: [reader] }).getMeter(METER_NAME));

    instruments.stored('stored', 0.02);
    instruments.stored('stored', 0.3);
    instruments.stored('failed', 1.5);
    instruments.closed('permission-denied');
    instruments.closed('token-expired');
    instruments.closed('token-expired');
    instruments.closed('Not one of ours: a message with an ID 0f0e0d0c');

    const m = await collected(reader);
    expect(points(m.get('arxtic.collab.stores'))).toEqual(
      expect.arrayContaining([
        { attributes: { 'arxtic.store.outcome': 'stored' }, value: 2 },
        { attributes: { 'arxtic.store.outcome': 'failed' }, value: 1 },
      ]),
    );
    const durations = m.get('arxtic.collab.store.duration')!;
    expect(durations.descriptor.unit).toBe('s');
    const stored = durations.dataPoints.find((p) => p.attributes['arxtic.store.outcome'] === 'stored')!.value as {
      count: number;
      sum: number;
    };
    expect(stored.count).toBe(2);
    expect(stored.sum).toBeCloseTo(0.32);
    expect(points(m.get('arxtic.collab.closes'))).toEqual(
      expect.arrayContaining([
        { attributes: { 'arxtic.collab.close_reason': 'permission-denied' }, value: 1 },
        { attributes: { 'arxtic.collab.close_reason': 'token-expired' }, value: 2 },
        { attributes: { 'arxtic.collab.close_reason': 'other' }, value: 1 },
      ]),
    );
  });

  it('reads documents, connections, unstored documents and the heap from the service at each collection', async () => {
    const reader = new TestReader();
    const instruments = new CollabMetrics(new MeterProvider({ readers: [reader] }).getMeter(METER_NAME));
    const state = { doc: 3, view: 1, connections: 7, unstored: 0, heap: 0.42 };
    const gauges: CollabGauges = {
      documents: () => ({ doc: state.doc, view: state.view }),
      connections: () => state.connections,
      unstored: () => state.unstored,
      heapUsed: () => state.heap,
    };
    instruments.observe(gauges);

    let m = await collected(reader);
    expect(points(m.get('arxtic.collab.documents'))).toEqual([
      { attributes: { 'arxtic.document.kind': 'doc' }, value: 3 },
      { attributes: { 'arxtic.document.kind': 'view' }, value: 1 },
    ]);
    expect(points(m.get('arxtic.collab.connections'))).toEqual([{ attributes: {}, value: 7 }]);
    expect(points(m.get('arxtic.collab.documents.unstored'))).toEqual([{ attributes: {}, value: 0 }]);
    expect(points(m.get('arxtic.collab.heap.used'))).toEqual([{ attributes: {}, value: 0.42 }]);

    Object.assign(state, { doc: 1, connections: 2, unstored: 1 });
    m = await collected(reader);
    expect(points(m.get('arxtic.collab.documents'))[0]!.value).toBe(1);
    expect(points(m.get('arxtic.collab.connections'))[0]!.value).toBe(2);
    expect(points(m.get('arxtic.collab.documents.unstored'))[0]!.value).toBe(1);
  });

  it('records into the no-op meter until telemetry starts, then into its provider', async () => {
    const off = startTelemetry({ endpoint: null, protocol: 'Grpc', serviceName: 'arxtic-collab' }, '0.6.0');
    new CollabMetrics().stored('stored', 0.1);
    await off.shutdown();

    const reader = new TestReader();
    const telemetry = startTelemetry(
      { endpoint: 'http://127.0.0.1:9', protocol: 'HttpProtobuf', serviceName: 'collab-eu' },
      '0.6.0',
      reader,
    );
    new CollabMetrics().stored('stored', 0.1);
    const { resourceMetrics } = await reader.collect();
    expect(resourceMetrics.resource.attributes).toMatchObject({ 'service.name': 'collab-eu', 'service.version': '0.6.0' });
    expect(points((await collected(reader)).get('arxtic.collab.stores'))).toEqual([
      { attributes: { 'arxtic.store.outcome': 'stored' }, value: 1 },
    ]);
    await telemetry.shutdown();
  });
});
