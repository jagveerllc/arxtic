import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideSettings, provideTestWorkspaces } from '@/core/testing';
import { BUILT_IN_CONNECTORS, ConnectorCatalog } from './connector-catalog';
import { CATALOG_URL, testCatalog, testDescriptor } from './testing';

function setup() {
  TestBed.configureTestingModule({
    providers: [
      provideHttpClient(),
      provideHttpClientTesting(),
      provideSettings(),
      provideTestWorkspaces(),
    ],
  });
  return { catalog: TestBed.inject(ConnectorCatalog), http: TestBed.inject(HttpTestingController) };
}

describe('ConnectorCatalog', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it('reads the catalog once, and puts it in the picker order', () => {
    const { catalog, http } = setup();
    catalog.load();
    catalog.load();
    http
      .expectOne(CATALOG_URL)
      .flush([...testCatalog(), testDescriptor({ type: 'Brand-new' as never, label: 'New' })]);
    catalog.load();

    expect(catalog.status()).toBe('ready');
    expect(
      catalog
        .descriptors()
        .map((d) => d.type)
        .slice(0, 4)
    ).toEqual(['WebPage', 'GitHub', 'Rss', 'Api']);
    expect(catalog.descriptors().at(-1)!.label).toBe('New');
  });

  it('lists the providers it can connect: set up, and with a way to connect', () => {
    const { catalog, http } = setup();
    catalog.load();
    http.expectOne(CATALOG_URL).flush(testCatalog());

    expect(catalog.connectableProviders()).toEqual(['github', 'notion', 'linear']);
    expect(catalog.forProvider('google').map((d) => d.type)).toEqual(['GoogleDrive']);
  });

  it('falls back to the built-in connectors, and tries again next time', () => {
    const { catalog, http } = setup();
    catalog.load();
    http.expectOne(CATALOG_URL).flush(null, { status: 404, statusText: 'Not Found' });

    expect(catalog.status()).toBe('fallback');
    expect(catalog.descriptors().length).toBe(BUILT_IN_CONNECTORS.length);
    expect(catalog.descriptor('GitHub')!.hookModes).toEqual(['GitHub']);
    expect(catalog.connectableProviders()).toEqual([]);

    catalog.load();
    http.expectOne(CATALOG_URL).flush(testCatalog());
    expect(catalog.status()).toBe('ready');
  });
});
