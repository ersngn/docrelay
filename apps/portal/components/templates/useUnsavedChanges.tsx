"use client";

import { Button } from "@docrelay/ui/button";
import { Dialog, DialogClose, DialogContent } from "@docrelay/ui/dialog";
import { useEffect, useRef, useState } from "react";

/*
 * Unsaved-changes protection of the BUS-12 builder (T02 design §13). While `dirty`:
 *  - reloading, closing the tab or leaving the site shows the browser's own confirmation (beforeunload);
 *  - a click on a same-origin link in the page (navigation, breadcrumbs, locale switch) is held and a dialog asks first;
 *    "Leave without saving" then performs the navigation, "Stay" keeps everything as it was.
 * Not covered: the browser's Back button inside the app (the App Router offers no cancellable navigation event). The
 * leave prompt never sends or stores the unsaved content.
 */
export function useUnsavedChanges(dirty: boolean, copy: { title: string; body: string; leave: string; stay: string; close: string }) {
  const [pending, setPending] = useState<string | null>(null);
  const dirtyRef = useRef(dirty);
  useEffect(() => {
    dirtyRef.current = dirty;
  }, [dirty]);

  useEffect(() => {
    const beforeUnload = (event: BeforeUnloadEvent) => {
      if (!dirtyRef.current) return;
      event.preventDefault();
      event.returnValue = "";
    };
    const click = (event: MouseEvent) => {
      if (!dirtyRef.current || event.defaultPrevented || event.button !== 0 || event.metaKey || event.ctrlKey || event.shiftKey || event.altKey) return;
      const anchor = (event.target as Element | null)?.closest?.("a[href]") as HTMLAnchorElement | null;
      if (anchor === null || anchor.target === "_blank" || anchor.hasAttribute("download")) return;
      const url = new URL(anchor.href, window.location.href);
      if (url.origin !== window.location.origin || (url.pathname === window.location.pathname && url.search === window.location.search)) return;
      event.preventDefault();
      event.stopPropagation();
      setPending(url.href);
    };
    window.addEventListener("beforeunload", beforeUnload);
    document.addEventListener("click", click, true);
    return () => {
      window.removeEventListener("beforeunload", beforeUnload);
      document.removeEventListener("click", click, true);
    };
  }, []);

  function leave() {
    const href = pending;
    setPending(null);
    dirtyRef.current = false;
    if (href !== null) window.location.assign(href);
  }

  const dialog = (
    <Dialog open={pending !== null} onOpenChange={(open) => { if (!open) setPending(null); }}>
      {pending !== null && (
        <DialogContent
          size="sm"
          title={copy.title}
          description={copy.body}
          closeLabel={copy.close}
          footer={
            <>
              <DialogClose asChild>
                <Button type="button" intent="secondary" data-unsaved-stay>
                  {copy.stay}
                </Button>
              </DialogClose>
              <Button type="button" intent="danger" onClick={leave} data-unsaved-leave>
                {copy.leave}
              </Button>
            </>
          }
        />
      )}
    </Dialog>
  );

  /** Allows the next navigation without asking (after a successful save that navigates). */
  const release = () => {
    dirtyRef.current = false;
  };

  return { dialog, release };
}
