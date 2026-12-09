import { useSyncExternalStore } from "react";

const noSubscription = () => () => {};

/**
 * False in the server render and until hydration, true afterwards (no effect, no extra render pass).
 *
 * Authentication forms disable their submit button until this is true, and declare `method="post"`: before hydration (or
 * without JavaScript) neither a click nor Enter can make the browser submit natively, which would put the typed address,
 * a password or other form data into a URL (I02 security review M-1; owner Decision 2 applies it to the I01 forms).
 */
export const useHydrated = () => useSyncExternalStore(noSubscription, () => true, () => false);
