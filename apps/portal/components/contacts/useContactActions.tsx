"use client";

import { Banner } from "@docrelay/ui/banner";
import { Toast, ToastProvider, ToastViewport } from "@docrelay/ui/toast";
import { useRouter } from "next/navigation";
import { useRef, useState, type ReactNode } from "react";

import type { Locale } from "../../lib/i18n/locales.ts";
import type { ContactMessages } from "../../lib/i18n/messages/contacts.ts";
import type { ContactApi, ContactFailure, LoadedContact } from "../../lib/contacts/contactApi.ts";
import { failureText } from "../../lib/contacts/failureText.ts";
import { ContactFormDrawer } from "./ContactFormDrawer.tsx";
import { ContactStateDialog } from "./ContactStateDialog.tsx";

type Drawer = { mode: "create"; loaded: null } | { mode: "edit"; loaded: LoadedContact };
type StateAction = { action: "archive" | "restore"; loaded: LoadedContact };

/*
 * The write actions shared by the directory and the detail page. Every edit, archive and restore starts from a fresh
 * GetContact, so its If-Match is the server's current ETag (C01-T02 D-1), never a version turned into a tag on the client.
 * A 403 from any write refreshes the route, so the server guard re-renders the page with the caller's current role (D-6).
 */
export function useContactActions({
  api,
  locale,
  copy,
  closeLabel,
  onChanged,
  onGone,
}: {
  api: ContactApi;
  locale: Locale;
  copy: ContactMessages;
  closeLabel: string;
  /** A contact was created or changed (the server's answer, with its new ETag). */
  onChanged: (changed: LoadedContact, how: "created" | "updated" | "archived" | "restored") => void;
  /** The contact no longer exists for this caller (404 while loading it for an action). */
  onGone: (contactId: string) => void;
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
      if (target?.isConnected) target.focus();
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
      // A full load on purpose (as in W01): the sign-in page starts a fresh session.
      // eslint-disable-next-line @next/next/no-location-assign-relative-destination
      window.location.assign(`/${locale}/login?reason=expired&returnTo=${encodeURIComponent(window.location.pathname)}`);
      return;
    }
    if (failure.kind === "notFound") onGone(contactId);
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
