# Commercial evidence and human review

The checklist JSON starts entirely `pending`. To mark an item approved, a qualified human must attach an evidence reference (public link, internal ticket ID, or redacted repository memo), reviewer identity/role and UTC timestamp. **Never commit identity documents, bank details, tax returns, private contracts or payment credentials.**

Legal/accounting work: keep raw documents in approved private counsel/accounting system; put only a short redacted decision in Git/Anytype. The `check-live` script cannot establish legality — approvals must be backed by actual supplier and human documentation. Do not let Claude self-approve, including through editing the JSON.
