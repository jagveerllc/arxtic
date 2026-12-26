import { Component, input } from '@angular/core';
import { RelativeTimePipe } from '@jagveerllc/platform/i18n';
import { citationHref, type CitedSource } from './suggestion-text';

/**
 * The sources behind a change: each source's name (a link when it has a web address), the quoted
 * excerpts, when it was fetched, and whether the quotes were found in the source or say otherwise. Text only: quotes
 * come from sources and models, so they're interpolated, never rendered as HTML; links open with `nofollow ugc`.
 */
@Component({
  selector: 'app-citation-list',
  standalone: true,
  imports: [RelativeTimePipe],
  template: `
    <ul class="live-citations" data-testid="citations">
      @for (cited of sources(); track $index) {
        @let citation = cited.source;
        <li class="live-citation" data-testid="citation">
          <div class="live-citation-source">
            @if (href(citation); as link) {
              <a
                [href]="link"
                target="_blank"
                rel="noopener noreferrer nofollow ugc"
                class="live-citation-name"
                >{{ citation.name }}</a
              >
            } @else {
              <span class="live-citation-name">{{ citation.name }}</span>
            }
            @if (citation.disagrees) {
              <span class="live-verified" data-tone="warning" i18n="a source">Says otherwise</span>
            } @else if (citation.verified) {
              <span
                class="live-verified"
                data-tone="success"
                title="The quote was found in the source"
                i18n-title
                i18n
                >Verified</span
              >
            } @else {
              <span
                class="live-verified"
                data-tone="warning"
                title="The quote wasn't found in the source"
                i18n-title
                i18n
                >Not verified</span
              >
            }
          </div>
          @for (quote of cited.quotes; track $index) {
            <q class="live-citation-quote">{{ quote }}</q>
          }
          @if (citation.fetchedAt) {
            <span class="live-citation-time" i18n="a source"
              >Fetched {{ citation.fetchedAt | relativeTime }}</span
            >
          }
        </li>
      } @empty {
        <li class="live-citation-none" i18n>No sources cited.</li>
      }
    </ul>
  `,
})
export class CitationListComponent {
  readonly sources = input.required<CitedSource[]>();
  readonly href = citationHref;
}
