"use client";

import { Banner } from "@docrelay/ui/banner";
import { Toast, ToastProvider, ToastViewport } from "@docrelay/ui/toast";
import { useRouter } from "next/navigation";
import { useRef, useState, type ReactNode } from "react";

import type { Locale } from "../../lib/i18n/locales.ts";
import type { ContactMessages } from "../../lib/i18n/messages/contacts.ts";
import type { ContactApi, ContactFailure, LoadedContact } from "../../lib/contacts/contactApi.ts";
import { failureText } from "../../lib/contacts/failureText.ts";
import { goToSignIn } from "../../lib/contacts/text.ts";
import { ContactFormDrawer } from "./ContactFormDrawer.tsx";
import { ContactStateDialog } from "./ContactStateDialog.tsx";

/**
 * Puts focus back on a control and scrolls it to the vertical centre. A save, archive or restore announces itself with a
 * toast along the bottom edge (full width on phones), which would otherwise sit on top of a control near that edge
 * (WCAG 2.4.11; C01-T03 CT9 on a 390×640 viewport).
 */
export function focusCentered(element: HTMLElement): void {
  element.focus({ preventScroll: true });
  element.scrollIntoView({ block: "center", inline: "nearest" });
}

type Drawer = { mode: "create"; loaded: null } | { mode: "edit"; loaded: LoadedContact };
type StateAction = { action: "archive" | "restore"; loaded: LoadedContact };

/*
 * The write actions shared by the directory and the detail page. Every edit, archive and restore uses a server ETag
 * (C01-T02 D-1): a row action loads the contact first; the detail page uses the ETag of its current load. A version is
 * never turned into a tag on the client, and a stale tag is answered by 412, never replaced silently.
 * A 403 from any write closes the open drawer or dialog, says so, and refreshes the route, so the server guard re-renders
 * the page with the caller's current role (D-6).
 */
export function useContactActions({
  api,
  locale,
  copy,
  closeLabel,
  onChanged,
  onGone,
  fallbackFocus,
}: {
  api: ContactApi;
  locale: Locale;
  copy: ContactMessages;
  closeLabel: string;
  /** A contact was created or changed (the server's answer, with its new ETag). */
  onChanged: (changed: LoadedContact, how: "created" | "updated" | "archived" | "restored") => void;
  /** The contact no longer exists for this caller (404 while loading it for an action). */
  onGone: (contactId: string) => void;
  /** Where focus goes when the control that opened a drawer or dialog no longer exists (a row that left the view). */
  fallbackFocus: () => HTMLElement | null;
}) {
  const router = useRouter();
  const [drawer, setDrawer] = useState<Drawer | null>(null);
  const [stateAction, setStateAction] = useState<StateAction | null>(null);
  const [toast, setToast] = useState<{ id: number; text: string } | null>(null);
  const [actionFailure, setActionFailure] = useState<string | null>(null);
  const [busy, setBusy] = useState<string | null>(null);
  const toastId = useRef(0);
  // The drawer and dialogs open programmatically (no Radix trigger), so focus is returned here explicitly: to the control
  // that opened them, when it still exists (a row that left the view has none).
  const opener = useRef<HTMLElement | null>(null);
  const rememberOpener = () => {
    opener.current = document.activeElement instanceof HTMLElement ? document.activeElement : null;
  };
  const restoreFocus = () => {
    const target = opener.current;
    opener.current = null;
    requestAnimationFrame(() => {
      // Only when focus was actually lost (the page body, or still inside the closing drawer or dialog). If something
      // already placed it (the directory refocuses a changed row after its list has committed), that wins: a fast
      // answer can arrive within this frame (C01-T02 CT6 (g)).
      const active = document.activeElement;
      const lost = active === null || active === document.body || !active.isConnected || active.closest("[role=dialog]") !== null;
      if (!lost) return;
      const next = target?.isConnected ? target : fallbackFocus();
      if (next) focusCentered(next);
    });
  };

  const announce = (text: string) => setToast({ id: ++toastId.current, text });

  async function fresh(contactId: string): Promise<LoadedContact | null> {
    const result = await api.get(contactId, locale);
    if (result.ok) return result.value;
    reportLoadFailure(contactId, result.failure);
    return null;
  }

  function reportLoadFailure(contactId: string, failure: ContactFailure) {
    if (failure.kind === "unauthenticated") {
      goToSignIn(locale);
      return;
    }
    if (failure.kind === "notFound") {
      setDrawer(null);
      setStateAction(null);
      onGone(contactId);
      restoreFocus();
    }
    const generic = failure.kind === "network" || failure.kind === "unavailable" || failure.kind === "unexpected";
    setActionFailure(failure.kind === "notFound" ? copy.failures.notFound : generic ? copy.failures.detailFailed : failureText(failure, "load", copy.failures));
  }

  async function withFresh(contactId: string, then: (loaded: LoadedContact) => void) {
    if (busy !== null) return;
    rememberOpener();
    setActionFailure(null);
    setBusy(contactId);
    const loaded = await fresh(contactId);
    setBusy(null);
    if (loaded !== null) then(loaded);
  }

  function forbidden() {
    setDrawer(null);
    setStateAction(null);
    setActionFailure(copy.failures.forbidden);
    restoreFocus();
    router.refresh();
  }

  const elements: ReactNode = (
    <>
      {actionFailure !== null && <Banner tone="error" title={actionFailure} live="assertive" onDismiss={() => setActionFailure(null)} dismissLabel={closeLabel} />}
      <ContactFormDrawer
        open={drawer !== null}
        mode={drawer?.mode ?? "create"}
        loaded={drawer?.mode === "edit" ? drawer.loaded : null}
        api={api}
        locale={locale}
        copy={copy}
        closeLabel={closeLabel}
        onOpenChange={(open) => {
          if (open) return;
          setDrawer(null);
          restoreFocus();
        }}
        onSaved={(saved, mode) => {
          setDrawer(null);
          restoreFocus();
          onChanged(saved, mode === "create" ? "created" : "updated");
          announce(mode === "create" ? copy.toasts.created : copy.toasts.updated);
        }}
        onReloadLatest={async () => (drawer?.mode === "edit" ? fresh(drawer.loaded.contact.id) : null)}
        onForbidden={forbidden}
      />
      <ContactStateDialog
        action={stateAction?.action ?? null}
        loaded={stateAction?.loaded ?? null}
        api={api}
        locale={locale}
        copy={copy}
        closeLabel={closeLabel}
        onClose={() => {
          setStateAction(null);
          restoreFocus();
        }}
        onDone={(changed, action) => {
          setStateAction(null);
          restoreFocus();
          onChanged(changed, action === "archive" ? "archived" : "restored");
          announce(action === "archive" ? copy.toasts.archived : copy.toasts.restored);
        }}
        onStale={async () => {
          const id = stateAction?.loaded.contact.id;
          setStateAction(null);
          restoreFocus();
          if (id === undefined) return;
          const latest = await fresh(id);
          if (latest !== null) onChanged(latest, "updated");
        }}
        onForbidden={forbidden}
      />
    </>
  );

  return {
    busy,
    openCreate: () => {
      rememberOpener();
      setActionFailure(null);
      setDrawer({ mode: "create", loaded: null });
    },
    openEdit: (contactId: string) => withFresh(contactId, (loaded) => setDrawer({ mode: "edit", loaded })),
    openState: (contactId: string, action: "archive" | "restore") => withFresh(contactId, (loaded) => setStateAction({ action, loaded })),
    /** The detail page already holds a fresh copy: open directly with its ETag. */
    editLoaded: (loaded: LoadedContact) => {
      rememberOpener();
      setDrawer({ mode: "edit", loaded });
    },
    stateLoaded: (loaded: LoadedContact, action: "archive" | "restore") => {
      rememberOpener();
      setStateAction({ action, loaded });
    },
    elements,
    toasts: (
      <>
        {toast !== null && <Toast key={toast.id} tone="success" title={toast.text} closeLabel={copy.toasts.close} defaultOpen onOpenChange={(open) => (open ? undefined : setToast(null))} />}
        <ToastViewport label={copy.toasts.region} />
      </>
    ),
    ToastProvider,
  };
}
