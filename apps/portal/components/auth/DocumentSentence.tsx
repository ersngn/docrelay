import { Link } from "@docrelay/ui/link";

/*
 * A sentence with one link to a legal document ("… Read the {link}."). The document opens in a new tab so a
 * half-filled form is not lost; the address comes from server configuration, never from user input.
 */
export function DocumentSentence({ sentence, linkText, href, newTabLabel }: { sentence: string; linkText: string; href: string; newTabLabel: string }) {
  const [before, after] = sentence.split("{link}");
  // One inline element, so a flex parent (the shared checkbox label below tablet width) keeps the spaces.
  return (
    <span>
      {before}
      <Link href={href} external newTabLabel={newTabLabel}>
        {linkText}
      </Link>
      {after}
    </span>
  );
}
