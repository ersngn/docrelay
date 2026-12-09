import type { Metadata } from "next";
import { redirect } from "next/navigation";

import { AccessState } from "../../../../components/AccessState.tsx";
import { SignedInFrame } from "../../../../components/workspaces/SignedInFrame.tsx";
import { WorkspaceList } from "../../../../components/workspaces/WorkspaceList.tsx";
import { redirectToSignIn } from "../../../../lib/auth/signInRedirect.ts";
import { currentBusinessSession } from "../../../../lib/auth/session.ts";
import { getMessages } from "../../../../lib/i18n/messages/index.ts";
import { localeParam } from "../../../../lib/i18n/params.ts";
import { currentDirectory } from "../../../../lib/workspaces/server.ts";

/*
 * AUTH-04 workspace selection (/tr/workspaces, /en/workspaces; W01, owner decision D-12): the default destination after
 * sign-in. The list is the caller's directory as the API returns it (active memberships of active workspaces only). No
 * workspace → onboarding. A failed read is "unavailable", never "no workspaces". No automatic entry, nothing remembered.
 * Never cached.
 */
export const dynamic = "force-dynamic";

type Props = { params: Promise<{ locale: string }> };

export async function generateMetadata({ params }: Props): Promise<Metadata> {
  return { title: getMessages(localeParam((await params).locale)).workspaces.selection.documentTitle };
}

export default async function WorkspaceSelectionPage({ params }: Props) {
  const locale = localeParam((await params).locale);
  const path = `/${locale}/workspaces`;
  const session = await currentBusinessSession();
  if (session.status === "signedOut") await redirectToSignIn(locale, path);
  if (session.status !== "signedIn") return <AccessState locale={locale} surface="business" reason="unavailable" />;

  const directory = await currentDirectory();
  if (directory.status === "signedOut") await redirectToSignIn(locale, path);
  if (directory.status !== "ok") return <AccessState locale={locale} surface="business" reason="unavailable" />;
  if (directory.value.items.length === 0 && directory.value.nextCursor === null) redirect(`/${locale}/onboarding`);

  const messages = getMessages(locale);
  const copy = messages.workspaces.selection;
  return (
    <SignedInFrame locale={locale}>
      <div className="flex flex-col gap-6">
        <div className="flex flex-col gap-2">
          <h1 className="type-page">{copy.title}</h1>
          <p className="text-dr-muted">{copy.intro}</p>
        </div>
        <WorkspaceList
          locale={locale}
          initial={directory.value.items.map(({ id, name, role }) => ({ id, name, role }))}
          nextCursor={directory.value.nextCursor}
          roleLabels={messages.shell.roles}
          copy={copy}
        />
        <a
          href={`/${locale}/onboarding`}
          className="self-start rounded-dr-md font-semibold text-dr-link underline-offset-4 hover:underline focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-dr-focus"
          data-create-link
        >
          {copy.create}
        </a>
      </div>
    </SignedInFrame>
  );
}
