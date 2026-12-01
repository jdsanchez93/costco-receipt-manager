import { HttpErrorResponse } from '@angular/common/http';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideAnimationsAsync } from '@angular/platform-browser/animations/async';
import { MatDialog } from '@angular/material/dialog';
import { MatSnackBar } from '@angular/material/snack-bar';
import { ActivatedRoute, Router, provideRouter } from '@angular/router';
import { AuthService } from '@auth0/auth0-angular';
import { BehaviorSubject, Observable, of, throwError } from 'rxjs';

import { SharedReceipt } from './shared-receipt';
import { ReceiptsApi } from '../api/receipts-api';
import {
  ReceiptItemDto,
  SharedMemberDto,
  SharedReceiptMemberResponse,
  SharedReceiptResponse,
} from '../api/types';
import { ConfirmDialog } from '../confirm-dialog/confirm-dialog';

const member = (id: number, displayName: string, hasJoined = false): SharedMemberDto => ({
  id,
  displayName,
  hasJoined,
});

const item = (id: number, price: number, assignedMemberIds: number[]): ReceiptItemDto => ({
  id,
  receiptId: 'abc',
  itemIndex: id,
  itemNumber: null,
  itemName: `Item ${id}`,
  price,
  discount: null,
  assignedMemberIds,
  createdAt: '2026-01-01T00:00:00Z',
});

/** Jordan uploaded it and has joined; John and Sam are placeholders. */
const response = (members = [member(1, 'Jordan', true), member(2, 'John'), member(3, 'Sam')]): SharedReceiptResponse => ({
  kind: 'public',
  receiptId: 'abc',
  items: [item(1, 10, [2]), item(2, 4, [2, 3]), item(3, 6, [])],
  members,
  ownerMemberId: 1,
  geometry: { subtotalMatch: { ocrSubtotal: null, calculatedSubtotal: 20, difference: null, matches: null } },
  shareInfo: { createdAt: '2026-01-01T00:00:00Z', expiresAt: '2026-02-01T00:00:00Z' },
});

describe('SharedReceipt', () => {
  let fixture: ComponentFixture<SharedReceipt>;
  let component: SharedReceipt;
  let apiSpy: { getSharedReceipt: ReturnType<typeof vi.fn>; claimSharedMember: ReturnType<typeof vi.fn> };
  let authSpy: { isAuthenticated$: BehaviorSubject<boolean>; loginWithRedirect: ReturnType<typeof vi.fn> };
  let dialogSpy: { open: ReturnType<typeof vi.fn> };
  let snackSpy: { open: ReturnType<typeof vi.fn> };
  let navigateSpy: ReturnType<typeof vi.spyOn>;

  beforeEach(() => localStorage.clear());

  function setup(opts: {
    shareToken?: string | null;
    query?: Record<string, string>;
    getSharedReceipt?: () => Observable<unknown>;
    claimSharedMember?: () => Observable<unknown>;
    signedIn?: boolean;
    /** What the confirmation closes with. */
    confirm?: boolean;
  } = {}): void {
    const token = 'shareToken' in opts ? opts.shareToken : 'tok-1';
    const query = opts.query ?? {};
    apiSpy = {
      getSharedReceipt: vi.fn().mockImplementation(() => (opts.getSharedReceipt ?? (() => of(response())))()),
      claimSharedMember: vi.fn().mockImplementation(
        () => (opts.claimSharedMember ?? (() => of({ receiptId: 'abc' })))(),
      ),
    };
    authSpy = {
      isAuthenticated$: new BehaviorSubject(opts.signedIn ?? false),
      loginWithRedirect: vi.fn().mockReturnValue(of(void 0)),
    };
    dialogSpy = { open: vi.fn().mockReturnValue({ afterClosed: () => of(opts.confirm ?? true) }) };
    snackSpy = { open: vi.fn() };

    TestBed.configureTestingModule({
      imports: [SharedReceipt],
      providers: [
        provideRouter([]),
        provideAnimationsAsync('noop'),
        { provide: ReceiptsApi, useValue: apiSpy },
        { provide: AuthService, useValue: authSpy },
        { provide: MatDialog, useValue: dialogSpy },
        { provide: MatSnackBar, useValue: snackSpy },
        {
          provide: ActivatedRoute,
          useValue: {
            snapshot: {
              paramMap: { get: (_: string) => token },
              queryParamMap: {
                has: (key: string) => key in query,
                get: (key: string) => query[key] ?? null,
              },
            },
          },
        },
      ],
    }).compileComponents();

    navigateSpy = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    fixture = TestBed.createComponent(SharedReceipt);
    component = fixture.componentInstance;
    fixture.detectChanges();
  }

  const host = () => fixture.nativeElement as HTMLElement;
  const text = () => (host().textContent ?? '').replace(/\s+/g, ' ');
  const button = (label: string) =>
    Array.from(host().querySelectorAll('button')).find(b => b.textContent?.trim() === label) ?? null;

  it('loads the shared receipt and renders items + totals', () => {
    setup();
    expect(component.state().kind).toBe('ok');
    expect(component.total()).toBe(20);
    expect(host().querySelector('app-receipt-items')).not.toBeNull();
    expect(host().querySelector('app-member-totals')).not.toBeNull();
    expect(text()).not.toContain('Back to receipt');
    expect(apiSpy.getSharedReceipt).toHaveBeenCalledWith('tok-1', false);
  });

  it('sends a member on to the receipt itself, replacing the share URL', () => {
    const memberResponse: SharedReceiptMemberResponse = { kind: 'member', receiptId: 'abc' };
    setup({ getSharedReceipt: () => of(memberResponse) });
    expect(navigateSpy).toHaveBeenCalledWith(['/app/receipts', 'abc'], { replaceUrl: true });
    expect(component.state().kind).toBe('loading');
  });

  it('asks for the public view under ?preview and links back to the receipt', () => {
    setup({ query: { preview: '1' } });
    expect(apiSpy.getSharedReceipt).toHaveBeenCalledWith('tok-1', true);
    const back = host().querySelector('a.preview-back');
    expect(back?.getAttribute('href')).toBe('/app/receipts/abc');
    expect(navigateSpy).not.toHaveBeenCalled();
  });

  it('shows an invalid/expired message on a 404', () => {
    setup({
      getSharedReceipt: () => throwError(() => new HttpErrorResponse({ status: 404, error: { error: 'nope' } })),
    });
    const s = component.state();
    expect(s.kind).toBe('error');
    if (s.kind === 'error') expect(s.message).toBe('This share link is invalid or has expired.');
  });

  it('shows a generic message on other errors', () => {
    setup({ getSharedReceipt: () => throwError(() => new HttpErrorResponse({ status: 500 })) });
    const s = component.state();
    if (s.kind === 'error') expect(s.message).toBe("Couldn't load this shared receipt.");
  });

  it('errors immediately when the route has no token', () => {
    setup({ shareToken: null });
    expect(component.state().kind).toBe('error');
  });

  describe('Which one are you?', () => {
    it('lists the spots nobody has joined, with what each comes to', () => {
      setup();
      expect(component.claimable().map(c => c.member.displayName)).toEqual(['John', 'Sam']);
      expect(text()).toContain('Which one are you?');
      const options = Array.from(host().querySelectorAll('.whoami__option'))
        .map(o => o.textContent!.replace(/\s+/g, ' ').trim());
      expect(options).toEqual(['John 2 items · $12.00', 'Sam 1 item · $2.00']);
      expect(text()).toContain("Don't see your name? Ask Jordan to add you.");
    });

    it('highlights the pick, and remembers it for this link', () => {
      setup();
      (host().querySelector('.whoami__option') as HTMLButtonElement).click();
      fixture.detectChanges();

      expect(text()).toContain("You're John");
      expect(text()).toContain('your share $12.00');
      expect(host().querySelectorAll('.item--mine')).toHaveLength(2);
      expect(host().querySelector('.party--mine')?.textContent).toContain('John');
      expect(localStorage.getItem('shared-receipt:tok-1:me')).toBe('2');
    });

    it('comes back to the remembered pick', () => {
      localStorage.setItem('shared-receipt:tok-1:me', '3');
      setup();
      expect(component.me()?.member.displayName).toBe('Sam');
    });

    it('forgets a remembered pick that someone has since joined as', () => {
      localStorage.setItem('shared-receipt:tok-1:me', '2');
      setup({ getSharedReceipt: () => of(response([member(1, 'Jordan', true), member(2, 'Jane Doe', true)])) });
      expect(component.me()).toBeNull();
    });

    it('"Not you?" goes back to the list', () => {
      setup();
      component.pick(2);
      fixture.detectChanges();
      button('Not you?')!.click();
      fixture.detectChanges();
      expect(text()).toContain('Which one are you?');
      expect(localStorage.getItem('shared-receipt:tok-1:me')).toBeNull();
    });

    it('is left out once everyone has joined, which brings back "Get started"', () => {
      setup({ getSharedReceipt: () => of(response([member(1, 'Jordan', true)])) });
      expect(text()).not.toContain('Which one are you?');
      expect(text()).toContain('Get started');
    });
  });

  describe('saving it, signed out', () => {
    it('signs up first, coming back to this link to claim the pick', () => {
      setup();
      component.pick(2);
      fixture.detectChanges();
      expect(text()).not.toContain('Get started');

      button('Create an account')!.click();

      expect(authSpy.loginWithRedirect).toHaveBeenCalledWith({
        appState: { target: '/shared-receipt/tok-1?claim=2' },
        authorizationParams: { screen_hint: 'signup' },
      });
    });

    it('signs in for someone who has an account', () => {
      setup();
      component.pick(2);
      fixture.detectChanges();

      button('I have an account')!.click();

      expect(authSpy.loginWithRedirect).toHaveBeenCalledWith({
        appState: { target: '/shared-receipt/tok-1?claim=2' },
      });
    });
  });

  describe('saving it, signed in', () => {
    it('confirms, claims, and opens the receipt in its place', () => {
      setup({ signedIn: true });
      component.pick(2);
      fixture.detectChanges();

      button('Save to my receipts')!.click();

      const [type, config] = dialogSpy.open.mock.calls[0];
      expect(type).toBe(ConfirmDialog);
      expect(config.data.title).toBe('Join as John?');
      expect(config.data.message).toBe(
        "You'll be able to edit this receipt, and you and Jordan will be added to each other's contacts.");
      expect(apiSpy.claimSharedMember).toHaveBeenCalledWith('tok-1', 2);
      expect(navigateSpy).toHaveBeenCalledWith(['/app/receipts', 'abc'], { replaceUrl: true });
    });

    it('claims nothing when the confirmation is cancelled', () => {
      setup({ signedIn: true, confirm: false });
      component.confirmClaim(member(2, 'John'));
      expect(apiSpy.claimSharedMember).not.toHaveBeenCalled();
    });

    it('says so and reloads when someone else just took the spot', () => {
      setup({
        signedIn: true,
        claimSharedMember: () =>
          throwError(() => new HttpErrorResponse({ status: 409, error: { error: 'Someone else just joined as John.' } })),
      });
      apiSpy.getSharedReceipt.mockClear();

      component.confirmClaim(member(2, 'John'));

      expect(snackSpy.open).toHaveBeenCalledWith('Someone else just joined as John.', 'Dismiss', { duration: 5000 });
      expect(apiSpy.getSharedReceipt).toHaveBeenCalledTimes(1);
      expect(component.busy()).toBe(false);
    });
  });

  describe('back from signing in with ?claim', () => {
    it('picks the spot, drops the parameter, and asks to confirm', () => {
      // Cancelled, so the pick is still there to see.
      setup({ signedIn: true, query: { claim: '3' }, confirm: false });

      expect(component.me()?.member.displayName).toBe('Sam');
      expect(navigateSpy).toHaveBeenCalledWith([], expect.objectContaining({
        queryParams: { claim: null },
        replaceUrl: true,
      }));
      expect(dialogSpy.open.mock.calls[0][1].data.title).toBe('Join as Sam?');
    });

    it('says so when that spot was taken meanwhile', () => {
      setup({
        signedIn: true,
        query: { claim: '2' },
        getSharedReceipt: () => of(response([member(1, 'Jordan', true), member(2, 'Jane Doe', true)])),
      });
      expect(dialogSpy.open).not.toHaveBeenCalled();
      expect(snackSpy.open).toHaveBeenCalledWith(
        'Someone has already joined as that person.', 'Dismiss', { duration: 5000 });
    });
  });
});
