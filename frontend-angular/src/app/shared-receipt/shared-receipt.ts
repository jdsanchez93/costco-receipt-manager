import { CurrencyPipe } from '@angular/common';
import { HttpErrorResponse } from '@angular/common/http';
import { Component, computed, inject, signal } from '@angular/core';
import { toSignal } from '@angular/core/rxjs-interop';
import { MatButtonModule } from '@angular/material/button';
import { MatDialog } from '@angular/material/dialog';
import { MatIconModule } from '@angular/material/icon';
import { MatProgressSpinnerModule } from '@angular/material/progress-spinner';
import { MatSnackBar } from '@angular/material/snack-bar';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { AuthService } from '@auth0/auth0-angular';
import { take } from 'rxjs';

import { ReceiptsApi } from '../api/receipts-api';
import { SharedMemberDto, SubtotalMatchDto } from '../api/types';
import { ConfirmDialog, ConfirmDialogData } from '../confirm-dialog/confirm-dialog';
import { errorText } from '../contacts/errors';
import { MemberTotals } from '../member-totals/member-totals';
import { ReceiptItems } from '../receipt-items/receipt-items';
import { ReceiptStats } from '../receipt-stats/receipt-stats';
import {
  EnrichedItem,
  Loadable,
  MemberTotal,
  computeMemberTotals,
  enrichItems,
  receiptTotal,
} from '../receipts/receipt-view';

interface SharedReceiptData {
  receiptId: string;
  items: EnrichedItem[];
  members: SharedMemberDto[];
  ownerMemberId: number | null;
  expiresAt: string;
  subtotalMatch: SubtotalMatchDto;
}

/** A spot someone could say is theirs, with what it comes to. */
interface Claimable {
  member: SharedMemberDto;
  totals: MemberTotal;
}

/**
 * Public receipt view reached via a share link (`/shared-receipt/:shareToken`).
 * No auth guard, no app shell. Reuses the presentational `<app-receipt-items>`
 * and `<app-member-totals>` from the authenticated detail page.
 *
 * "Which one are you?" lists the spots nobody has joined yet. Picking one
 * highlights its items and share, remembered per link on this device, and
 * offers to save the receipt: signed in, that's a confirmation and the claim;
 * signed out, it's Auth0 (sign-up first, since most people a link reaches
 * are new), coming back with `?claim=<memberId>` to confirm.
 *
 * A signed-in visitor who is already a member is sent on to the receipt
 * itself — the backend recognizes them from the token the interceptor
 * attaches. `?preview` (the share-links panel's Preview action) opts out,
 * so a member can see what everyone else with the link sees.
 */
@Component({
  selector: 'app-shared-receipt',
  imports: [
    CurrencyPipe,
    RouterLink,
    MatButtonModule,
    MatIconModule,
    MatProgressSpinnerModule,
    MemberTotals,
    ReceiptItems,
    ReceiptStats,
  ],
  templateUrl: './shared-receipt.html',
  styleUrl: './shared-receipt.scss',
})
export class SharedReceipt {
  private api = inject(ReceiptsApi);
  private auth = inject(AuthService);
  private dialog = inject(MatDialog);
  private snackBar = inject(MatSnackBar);
  private route = inject(ActivatedRoute);
  private router = inject(Router);

  private readonly shareToken = this.route.snapshot.paramMap.get('shareToken') ?? '';
  readonly preview = this.route.snapshot.queryParamMap.has('preview');

  /** Undefined until Auth0 has settled whether there's a session. */
  readonly signedIn = toSignal(this.auth.isAuthenticated$);

  state = signal<Loadable<SharedReceiptData>>({ kind: 'loading' });
  /** The spot the visitor said is theirs. */
  readonly meId = signal<number | null>(this.remembered());
  /** A claim is in flight. */
  readonly busy = signal(false);

  total = computed(() => {
    const s = this.state();
    return s.kind === 'ok' ? receiptTotal(s.data.items) : 0;
  });

  /** The spots without an account behind them, which are the ones anyone can claim. */
  readonly claimable = computed<Claimable[]>(() => {
    const s = this.state();
    if (s.kind !== 'ok') return [];
    const totals = new Map(
      computeMemberTotals(s.data.items, s.data.members).perMember.map(t => [t.memberId, t]),
    );
    // `=== false`, not `!`: an API from before claims sends no hasJoined,
    // and then nothing is claimable rather than everyone.
    return s.data.members
      .filter(m => m.hasJoined === false)
      .map(m => ({ member: m, totals: totals.get(m.id)! }));
  });

  /** The visitor's pick, while it's still claimable. */
  readonly me = computed(() => this.claimable().find(c => c.member.id === this.meId()) ?? null);

  /** Who uploaded it: who a claimer meets, and who adds anyone missing. */
  readonly ownerName = computed(() => {
    const s = this.state();
    if (s.kind !== 'ok') return null;
    return s.data.members.find(m => m.id === s.data.ownerMemberId)?.displayName ?? null;
  });

  constructor() {
    if (this.shareToken) this.load();
    else this.state.set({ kind: 'error', message: 'This share link is invalid or has expired.' });
  }

  load(): void {
    this.state.set({ kind: 'loading' });
    this.api.getSharedReceipt(this.shareToken, this.preview).subscribe({
      next: res => {
        if (res.kind === 'member') {
          // Stays 'loading' through the navigation. Replacing the history
          // entry keeps Back from landing here only to be sent on again.
          this.router.navigate(['/app/receipts', res.receiptId], { replaceUrl: true });
          return;
        }
        this.state.set({
          kind: 'ok',
          data: {
            receiptId: res.receiptId,
            items: enrichItems(res.items, res.members),
            members: res.members,
            ownerMemberId: res.ownerMemberId,
            expiresAt: res.shareInfo.expiresAt,
            subtotalMatch: res.geometry.subtotalMatch,
          },
        });
        this.resumeClaim();
      },
      error: (err: unknown) =>
        this.state.set({
          kind: 'error',
          message:
            err instanceof HttpErrorResponse && err.status === 404
              ? 'This share link is invalid or has expired.'
              : "Couldn't load this shared receipt.",
        }),
    });
  }

  /** "That's me", or null for "Not you?". */
  pick(memberId: number | null): void {
    this.meId.set(memberId);
    try {
      if (memberId === null) localStorage.removeItem(this.storageKey);
      else localStorage.setItem(this.storageKey, String(memberId));
    } catch {
      // Private mode, or storage blocked: the pick just won't outlast the page.
    }
  }

  /** Signed out: Auth0's sign-up, which links to sign-in for anyone with an account. */
  signUp(): void {
    this.signInToClaim(true);
  }

  signIn(): void {
    this.signInToClaim(false);
  }

  /** "Join as John?", then the claim, then the receipt itself. */
  confirmClaim(member: SharedMemberDto): void {
    if (this.busy()) return;
    const owner = this.ownerName();
    this.dialog
      .open<ConfirmDialog, ConfirmDialogData, boolean>(ConfirmDialog, {
        data: {
          title: `Join as ${member.displayName}?`,
          message:
            `You'll be able to edit this receipt, and you and ${owner ?? 'the person who uploaded it'} ` +
            `will be added to each other's contacts.`,
          confirmLabel: 'Join',
        },
      })
      .afterClosed()
      .subscribe(ok => {
        if (ok !== true) return;
        this.busy.set(true);
        this.api.claimSharedMember(this.shareToken, member.id).subscribe({
          next: res => {
            this.pick(null);
            this.router.navigate(['/app/receipts', res.receiptId], { replaceUrl: true });
          },
          // Someone else just took the spot, or the visitor is on the
          // receipt already: the reload shows what's left, or sends a
          // member on to the receipt.
          error: err => {
            this.busy.set(false);
            this.snackBar.open(errorText(err, "Couldn't save this receipt."), 'Dismiss', { duration: 5000 });
            this.load();
          },
        });
      });
  }

  private signInToClaim(signUp: boolean): void {
    const me = this.me();
    if (!me) return;
    this.auth.loginWithRedirect({
      appState: { target: `/shared-receipt/${encodeURIComponent(this.shareToken)}?claim=${me.member.id}` },
      ...(signUp ? { authorizationParams: { screen_hint: 'signup' } } : {}),
    });
  }

  /**
   * Back from Auth0 with `?claim=<memberId>`: pick it and ask to confirm,
   * once, dropping the parameter so a reload doesn't ask again.
   */
  private resumeClaim(): void {
    const claim = Number(this.route.snapshot.queryParamMap.get('claim'));
    if (!claim) return;
    this.router.navigate([], {
      relativeTo: this.route,
      queryParams: { claim: null },
      queryParamsHandling: 'merge',
      replaceUrl: true,
    });

    const spot = this.claimable().find(c => c.member.id === claim);
    if (!spot) {
      this.snackBar.open('Someone has already joined as that person.', 'Dismiss', { duration: 5000 });
      return;
    }
    this.pick(claim);
    this.auth.isAuthenticated$.pipe(take(1)).subscribe(authed => {
      if (authed) this.confirmClaim(spot.member);
    });
  }

  private get storageKey(): string {
    return `shared-receipt:${this.shareToken}:me`;
  }

  private remembered(): number | null {
    try {
      const raw = localStorage.getItem(this.storageKey);
      return raw === null ? null : Number(raw) || null;
    } catch {
      return null;
    }
  }
}
