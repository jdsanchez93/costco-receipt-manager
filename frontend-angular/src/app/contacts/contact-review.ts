import { Injectable, computed, inject, signal } from '@angular/core';

import { ContactsApi } from '../api/contacts-api';
import { ClaimReviewDto, DuplicateContactsDto } from '../api/types';

/**
 * What the contacts page's "Needs review" holds — people who joined through
 * a share link, and placeholders that share a name — shared so the side nav
 * can badge it. The shell loads it once; the contacts pages refresh it after
 * anything that could change it.
 */
@Injectable({ providedIn: 'root' })
export class ContactReview {
  private api = inject(ContactsApi);

  readonly claims = signal<ClaimReviewDto[]>([]);
  readonly duplicates = signal<DuplicateContactsDto[]>([]);
  readonly count = computed(() => this.claims().length + this.duplicates().length);

  /** Best-effort: a failed check leaves the last answer, and the page still works. */
  refresh(): void {
    this.api.getReview().subscribe({
      next: review => {
        // An API from before claims sends none.
        this.claims.set(review.claims ?? []);
        this.duplicates.set(review.duplicates);
      },
      error: () => {},
    });
  }
}
