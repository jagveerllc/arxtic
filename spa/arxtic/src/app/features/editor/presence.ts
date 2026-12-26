import { Component, computed, input } from '@angular/core';
import type { Peer, SaveState } from './collab/collab-session';

/** Initials for an avatar: the first letters of the first and last word. */
export function initials(name: string): string {
  const words = name.trim().split(/\s+/).filter(Boolean);
  if (words.length === 0) return '?';
  const first = [...(words[0] ?? '')][0] ?? '';
  const last = words.length > 1 ? ([...(words[words.length - 1] ?? '')][0] ?? '') : '';
  return (first + last).toUpperCase();
}

const MAX_AVATARS = 4;

/** What presence says about a person: whether they're a guest, and whether they can only read. */
export function peerRoles(peer: Pick<Peer, 'guest' | 'readOnly'>): string[] {
  return [...(peer.guest ? ['guest'] : []), ...(peer.readOnly ? ['viewing'] : [])];
}

/**
 * Who else has the document open: avatars in their caret colour. Readers (View and Comment, and everyone on a
 * reader document) are ringed in grey, and guests, whom a document was shared with, carry a "G" badge (C17).
 */
@Component({
  selector: 'app-presence',
  standalone: true,
  host: { class: 'editor-presence' },
  template: `
    @if (peers().length > 0) {
      <ul class="flex -space-x-1.5" [attr.aria-label]="label()" data-testid="presence">
        @for (peer of shown(); track peer.id) {
          <li
            class="editor-avatar"
            [style.--peer-color]="peer.color"
            [class.is-viewer]="peer.readOnly"
            [class.is-guest]="peer.guest"
            [title]="title(peer)"
            [attr.data-testid]="'presence-' + peer.id"
          >
            <span aria-hidden="true">{{ initials(peer.name) }}</span>
            @if (peer.guest) {
              <span class="editor-avatar-badge" aria-hidden="true" data-testid="presence-guest"
                >G</span
              >
            }
            <span class="sr-only">{{ spoken(peer) }}</span>
          </li>
        }
        @if (hidden() > 0) {
          <li class="editor-avatar editor-avatar-more" [title]="hiddenNames()">+{{ hidden() }}</li>
        }
      </ul>
    }
  `,
})
export class PresenceComponent {
  readonly peers = input.required<Peer[]>();
  readonly shown = computed(() => this.peers().slice(0, MAX_AVATARS));
  readonly hidden = computed(() => Math.max(0, this.peers().length - MAX_AVATARS));
  readonly hiddenNames = computed(() =>
    this.peers()
      .slice(MAX_AVATARS)
      .map((p) => this.title(p))
      .join(', ')
  );
  readonly label = computed(() => {
    const count = this.peers().length;
    return count === 1
      ? $localize`1 other person here`
      : $localize`${count}:count: other people here`;
  });
  readonly initials = initials;

  /** "Ada (guest, viewing)". */
  title(peer: Peer): string {
    const roles = peerRoles(peer);
    return roles.length ? `${peer.name} (${roles.join(', ')})` : peer.name;
  }

  /** "Ada, guest, viewing", for screen readers. */
  spoken(peer: Peer): string {
    return [peer.name, ...peerRoles(peer)].join(', ');
  }
}

const SAVE_LABELS: Record<SaveState | 'readOnly', () => string> = {
  connecting: () => $localize`Connecting…`,
  saving: () => $localize`Saving…`,
  saved: () => $localize`Saved`,
  offline: () => $localize`Offline`,
  denied: () => $localize`Can't connect`,
  removed: () => $localize`Access removed`,
  readOnly: () => $localize`View only`,
};

/** The save indicator: connecting, saving, saved, offline (edits wait and sync on reconnect), or view only. */
@Component({
  selector: 'app-save-status',
  standalone: true,
  host: { class: 'editor-save-status', role: 'status', 'aria-live': 'polite' },
  template: `
    <span class="editor-save-dot" [attr.data-state]="shownState()" aria-hidden="true"></span>
    <span data-testid="save-status" [attr.data-state]="shownState()" [title]="hint()">{{
      text()
    }}</span>
  `,
})
export class SaveStatusComponent {
  readonly state = input.required<SaveState>();
  readonly readOnly = input(false);
  readonly unsaved = input(false);
  /** Unsaved, but safe on this device. */
  readonly kept = input(false);

  readonly shownState = computed(() => {
    if (this.state() === 'saved' && this.unsaved()) return 'unsaved';
    return this.readOnly() &&
      !this.unsaved() &&
      (this.state() === 'saved' || this.state() === 'saving')
      ? 'readOnly'
      : this.state();
  });
  readonly text = computed(() => {
    const state = this.shownState();
    if (state === 'unsaved') return $localize`Unsaved changes`;
    if (state !== 'offline' || !this.unsaved()) return SAVE_LABELS[state]();
    return this.kept()
      ? $localize`Offline · changes kept on this device`
      : $localize`Offline · changes not synced`;
  });
  readonly hint = computed(() =>
    this.shownState() !== 'offline'
      ? ''
      : this.kept()
        ? $localize`They sync when the connection is back, or when you open this document here again.`
        : $localize`Your changes stay in this tab and sync when the connection is back. Keep the tab open.`
  );
}
