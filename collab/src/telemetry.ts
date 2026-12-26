// Metrics over OTLP (Telemetry:*, docs/configuration.md#telemetry): the collab service's meter `Arxtic.Collab`,
// exported to the OpenTelemetry collector the API and the worker send to. Off until Telemetry__OtlpEndpoint is set;
// the instruments then record into a no-op meter. Attributes never carry names, content or IDs.
import { metrics, type Meter } from '@opentelemetry/api';
import { OTLPMetricExporter as GrpcMetricExporter } from '@opentelemetry/exporter-metrics-otlp-grpc';
import { OTLPMetricExporter as ProtobufMetricExporter } from '@opentelemetry/exporter-metrics-otlp-proto';
import { resourceFromAttributes } from '@opentelemetry/resources';
import { MeterProvider, PeriodicExportingMetricReader, type IMetricReader } from '@opentelemetry/sdk-metrics';
import { hostname } from 'node:os';

export type TelemetryProtocol = 'Grpc' | 'HttpProtobuf';

export interface TelemetrySettings {
  /** The collector's OTLP endpoint; null: no telemetry. */
  endpoint: string | null;
  protocol: TelemetryProtocol;
  serviceName: string;
}

export const METER_NAME = 'Arxtic.Collab';

export type StoreOutcome = 'stored' | 'failed' | 'deleted';

/** What the service reads when a metric is collected (the observable instruments). */
export interface CollabGauges {
  /** Loaded documents by kind: full documents (`doc`) and reader documents (`view`). */
  documents(): { doc: number; view: number };
  connections(): number;
  /** Documents whose last store failed: their changes are only in memory until a retry stores them. */
  unstored(): number;
  /** The share of the heap in use, 0 to 1, which Collab:HeapGuardPercent compares against. */
  heapUsed(): number;
}

/** The service's instruments. Without telemetry they record into the API's no-op meter. */
export class CollabMetrics {
  private readonly stores;
  private readonly storeDuration;
  private readonly closes;

  constructor(private readonly meter: Meter = metrics.getMeter(METER_NAME)) {
    this.stores = meter.createCounter('arxtic.collab.stores', {
      description: 'Stores of a document (its state, projection and versions in one transaction)',
      unit: '{store}',
    });
    this.storeDuration = meter.createHistogram('arxtic.collab.store.duration', {
      description: 'How long a store took',
      unit: 's',
      advice: {
        explicitBucketBoundaries: [0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10],
      },
    });
    this.closes = meter.createCounter('arxtic.collab.closes', {
      description: 'Connections the service refused or closed, by the reason it gave the client',
      unit: '{connection}',
    });
  }

  stored(outcome: StoreOutcome, seconds: number): void {
    this.stores.add(1, { 'arxtic.store.outcome': outcome });
    this.storeDuration.record(seconds, { 'arxtic.store.outcome': outcome });
  }

  /**
   * A connection refused (`permission-denied`, `unavailable`, `too-many-connections`, ...) or closed by the service
   * (`access-changed`, `token-expired`, `connection-lifetime`, `too-large`, `rate-limited`, ...). The reasons are the
   * service's own words; anything else counts as `other`.
   */
  closed(reason: string): void {
    this.closes.add(1, {
      'arxtic.collab.close_reason': /^[a-z][a-z-]{0,39}$/.test(reason) ? reason : 'other',
    });
  }

  /** The observable instruments, read from the service at each collection. */
  observe(gauges: CollabGauges): void {
    const documents = this.meter.createObservableUpDownCounter('arxtic.collab.documents', {
      description: 'Documents loaded in memory',
      unit: '{document}',
    });
    const connections = this.meter.createObservableUpDownCounter('arxtic.collab.connections', {
      description: 'Open WebSocket connections to documents',
      unit: '{connection}',
    });
    const unstored = this.meter.createObservableGauge('arxtic.collab.documents.unstored', {
      description: 'Documents whose last store failed (their changes are only in memory until a retry stores them)',
      unit: '{document}',
    });
    const heap = this.meter.createObservableGauge('arxtic.collab.heap.used', {
      description: 'The share of the heap in use (Collab:HeapGuardPercent refuses new documents above it)',
      unit: '1',
    });
    this.meter.addBatchObservableCallback(
      (result) => {
        const loaded = gauges.documents();
        result.observe(documents, loaded.doc, {
          'arxtic.document.kind': 'doc',
        });
        result.observe(documents, loaded.view, {
          'arxtic.document.kind': 'view',
        });
        result.observe(connections, gauges.connections());
        result.observe(unstored, gauges.unstored());
        result.observe(heap, gauges.heapUsed());
      },
      [documents, connections, unstored, heap],
    );
  }
}

export interface Telemetry {
  /** Exports what is left and stops; a no-op without telemetry. */
  shutdown(): Promise<void>;
}

/**
 * Starts exporting metrics when an endpoint is set: registers the global meter provider, so start it before the service
 * makes its instruments. Every minute by default (`OTEL_METRIC_EXPORT_INTERVAL`); `OTEL_EXPORTER_OTLP_HEADERS` and
 * `OTEL_EXPORTER_OTLP_TIMEOUT` apply as in the API.
 */
export function startTelemetry(settings: TelemetrySettings, version: string, reader?: IMetricReader): Telemetry {
  if (!settings.endpoint) return { shutdown: async () => undefined };
  const exporter =
    settings.protocol === 'Grpc'
      ? new GrpcMetricExporter({ url: settings.endpoint })
      : new ProtobufMetricExporter({
          url: `${settings.endpoint.replace(/\/+$/, '')}/v1/metrics`,
        });
  const provider = new MeterProvider({
    resource: resourceFromAttributes({
      'service.name': settings.serviceName,
      'service.version': version,
      'host.name': hostname(),
    }),
    readers: [
      reader ??
        new PeriodicExportingMetricReader({
          exporter,
          exportIntervalMillis: exportInterval(),
        }),
    ],
  });
  metrics.setGlobalMeterProvider(provider);
  return { shutdown: () => provider.shutdown() };
}

/** OTEL_METRIC_EXPORT_INTERVAL in milliseconds, as the SDK reads it; one minute otherwise. */
function exportInterval(): number {
  const raw = Number(process.env['OTEL_METRIC_EXPORT_INTERVAL']);
  return Number.isInteger(raw) && raw >= 1000 ? raw : 60_000;
}
