// English marketing copy. This object defines the dictionary shape; tr.ts must match it exactly
// (enforced by the type below and by test/unit/content.test.ts).
// Truthfulness rules: DocRelay is in development. Describe product capabilities as planned/designed,
// never as available. No prices, customers, testimonials, statistics or certifications.

const en = {
  meta: {
    siteName: "DocRelay",
    previewNotice: "Preview site · DocRelay is in development and is a working name",
    ogAlt: "DocRelay preview: collect documents in one place",
    previewLabel: "Preview notice",
  },
  common: {
    skipToContent: "Skip to main content",
    conceptLabel: "Concept design · illustrative data",
    planned: "Planned for first beta",
    getEarlyAccess: "Preview the early-access form",
    seeHowItWorks: "See how it works",
    learnMore: "Learn more",
    breadcrumbHome: "Home",
  },
  nav: {
    label: "Main",
    features: "Features",
    howItWorks: "How it works",
    useCases: "Use cases",
    security: "Security",
    earlyAccess: "Early access",
    home: "DocRelay home",
    openMenu: "Open menu",
    closeMenu: "Close menu",
  },
  language: {
    /** Name of the OTHER language, shown in its own language. */
    otherName: "Türkçe",
    otherLabel: "Bu sayfayı Türkçe görüntüle",
    otherCode: "TR",
  },
  pages: {
    home: {
      title: "DocRelay: stop chasing documents",
      description:
        "DocRelay is being built to help businesses request, collect, review and follow up on documents from clients, employees and suppliers in one place.",
    },
    features: {
      title: "Features planned for the first beta",
      description:
        "Reusable request templates, a no-account recipient link, file review with clear rejection reasons, reminders and tracking: what DocRelay is designed to do.",
    },
    howItWorks: {
      title: "How it works",
      description:
        "Request, upload, review. See how a DocRelay request is designed to move from your team to the recipient and back.",
    },
    useCases: {
      title: "Use cases across industries",
      description:
        "Accounting, legal, HR, suppliers, real estate, relocation, education and insurance teams all collect documents. One sector-neutral workflow for each of them.",
    },
    security: {
      title: "Security approach",
      description:
        "How DocRelay is designed to protect documents: workspace isolation, private storage, scanning before access and scoped recipient links. Status and limits stated plainly.",
    },
    earlyAccess: {
      title: "Early access and founding customers",
      description:
        "Preview the planned early-access form for the DocRelay founding customer list. The list is not open yet, nothing is collected and no payment is taken.",
    },
  },
  home: {
    hero: {
      eyebrow: "Document requests, without the chase",
      title: "Stop chasing documents. Collect everything in one place.",
      titleLead: "Stop chasing documents.",
      titleRest: "Collect everything in one place.",
      lead: "DocRelay is being built for teams who request files from clients, employees and suppliers. Send one clear checklist, let people upload from any device without an account, and see exactly what is still missing.",
      status: "In development. No payment is collected.",
    },
    problem: {
      eyebrow: "The problem",
      heading: "Documents arrive everywhere except where you need them.",
      lead: "A single request turns into a trail of messages. Someone keeps the real checklist in their head or in a spreadsheet, and every reminder is written by hand.",
      before: "Today",
      after: "With one request",
      channels: [
        { label: "Email attachments", detail: "Split across threads, forwarded, renamed." },
        { label: "Chat messages", detail: "Photos of paperwork with no context." },
        { label: "Shared folders", detail: "Uploaded without telling anyone." },
        { label: "Manual reminders", detail: "Repeated for items that already arrived." },
      ],
      resolution: [
        "One checklist per recipient, defined once",
        "Every item has a visible status",
        "Reminders only ask for what is still missing",
        "Rejected files come back with a clear reason",
      ],
    },
    workflow: {
      eyebrow: "How it works",
      heading: "Request. Upload. Review.",
      lead: "Three steps, the same for every industry. Each step is designed around a single question: what is still missing?",
      steps: [
        {
          title: "Request",
          body: "Choose the documents and information you need, mark what is required, set a due date and send a personal link.",
        },
        {
          title: "Upload",
          body: "Recipients open the link on a phone or computer, see exactly what is asked and upload without creating an account.",
        },
        {
          title: "Review and follow up",
          body: "Accept or reject each item with a reason. Reminders go out automatically and only mention what is still outstanding.",
        },
      ],
    },
    preview: {
      eyebrow: "Product concept",
      heading: "Know the state of every request at a glance.",
      lead: "An early design of a single request. Each required item carries its own status, so nobody has to reconstruct the checklist from an inbox.",
      note: "This is a concept design with illustrative data, not a screenshot of a working product.",
    },
    useCases: {
      eyebrow: "Use cases",
      heading: "One workflow for every team that collects documents.",
      lead: "DocRelay is sector-neutral. These are examples of how different teams could use the same request, upload and review flow.",
      cta: "Explore use cases",
    },
    security: {
      eyebrow: "Security approach",
      heading: "Designed for sensitive documents from the start.",
      lead: "Security is part of the architecture, not an add-on. It has not yet been independently audited, and we say so.",
      points: [
        "Each workspace's data is designed to stay isolated",
        "Files are to be kept in private storage",
        "Uploads are to be scanned before anyone can open them",
        "Recipient links are designed to open a single request and to expire or be revoked",
      ],
      cta: "Read our security approach",
    },
    faq: {
      heading: "Frequently asked questions",
      items: [
        {
          q: "Can I use DocRelay today?",
          a: "Not yet. DocRelay is in development and this site is a preview. The early access list is not open yet; this site only previews the planned form.",
        },
        {
          q: "Will recipients need to create an account?",
          a: "No. The planned design gives each recipient a personal, secure link that opens only their request. They can upload from a phone or a computer.",
        },
        {
          q: "Which industries is DocRelay for?",
          a: "Any team that requests documents from other people: accounting, legal, HR, supplier management, real estate, relocation services, education, insurance and more. The product is sector-neutral; there are no industry-specific modules.",
        },
        {
          q: "Does joining the founding customer list cost anything?",
          a: "No. No payment is collected now. Joining does not guarantee access or discounts, and it is not a contract or a reservation.",
        },
        {
          q: "What happens to what I type into the early access form?",
          a: "Nothing leaves your browser. The form is a preview: it checks your input but is not sent or stored. Real registration will open only after our privacy notice and data processing have been reviewed.",
        },
        {
          q: "Is DocRelay certified or audited?",
          a: "No. No independent security audit or certification has been completed. Our security page describes what the product is designed to do and what is still pending.",
        },
        {
          q: "Will it replace our cloud drive or document management system?",
          a: "No. DocRelay focuses on requesting, collecting and checking documents. It is designed to work alongside the storage and business tools you already use.",
        },
      ],
    },
  },
  preview: {
    windowTitle: "Request",
    title: "Supplier onboarding pack",
    recipient: "Example Supplier Co.",
    recipientLabel: "Recipient",
    due: "Due in 5 days",
    progress: "1 of 4 required items accepted",
    reminder: "Next reminder asks only for the 3 open items",
    statuses: {
      accepted: "Accepted",
      review: "Ready for review",
      rejected: "Needs correction",
      pending: "Waiting for upload",
    },
    items: [
      { name: "Tax registration certificate", status: "accepted", note: "Accepted by reviewer" },
      { name: "Signed supplier agreement", status: "review", note: "Uploaded, awaiting review" },
      { name: "Bank account letter", status: "rejected", note: "Reason: page 2 is missing" },
      { name: "Insurance certificate", status: "pending", note: "Not uploaded yet" },
    ],
  },
  features: {
    hero: {
      eyebrow: "Features",
      title: "Everything a document request needs. Nothing it doesn't.",
      lead: "These are the capabilities planned for the first DocRelay beta. They are being built now; none of them is available yet.",
    },
    statusNote: "Status: planned for the first beta. Details may change as we test with early users.",
    groups: [
      {
        title: "Requests and templates",
        items: [
          { title: "Reusable templates", body: "Define a checklist once (files, short answers, dates, choices) and reuse it for every new request." },
          { title: "Required and optional items", body: "Mark what is mandatory, add instructions to each item and set a due date." },
          { title: "Bulk requests", body: "Send the same checklist to many recipients. Each one gets a separate, private request." },
        ],
      },
      {
        title: "Recipient experience",
        items: [
          { title: "No account needed", body: "Recipients open a personal link and see only what was asked of them." },
          { title: "Works on any device", body: "Pick files or use the phone camera, see progress and come back later to finish." },
          { title: "Turkish and English", body: "Recipients can switch the interface language; your own item titles are never machine-translated." },
        ],
      },
      {
        title: "Review and resubmission",
        items: [
          { title: "Accept or reject per item", body: "Review each file on its own. Rejection requires a reason the recipient can read." },
          { title: "Clean resubmission", body: "A corrected upload becomes a new version; earlier versions are kept according to your retention policy." },
          { title: "Complete only when complete", body: "A request is not marked complete until every required item has been accepted." },
        ],
      },
      {
        title: "Reminders and tracking",
        items: [
          { title: "Automatic reminders", body: "A default schedule around the due date that you can adjust. Reminders list only open items." },
          { title: "Clear status overview", body: "See active, overdue and ready-for-review requests, filter them and find who is blocking what." },
          { title: "Activity history", body: "Invitations, uploads, reviews and downloads are planned to be recorded for your team to check later." },
        ],
      },
      {
        title: "Team and export",
        items: [
          { title: "Workspaces and roles", body: "Invite colleagues with roles that control who can create, review and download." },
          { title: "Contacts and import", body: "Keep recipients in one place, group them and import them from a CSV file." },
          { title: "Organised export", body: "Export accepted files for a request or batch as an organised archive." },
        ],
      },
    ],
    notIncluded: {
      heading: "Not in the first release",
      lead: "To keep the first beta focused, these are deliberately out of scope. We will not present them as available.",
      items: [
        "AI document classification or OCR",
        "WhatsApp or SMS delivery",
        "Electronic signatures",
        "Native iOS and Android apps",
        "Enterprise single sign-on",
        "Industry-specific integrations",
      ],
    },
  },
  howItWorks: {
    hero: {
      eyebrow: "How it works",
      title: "From request to accepted file, in three steps.",
      lead: "This is how a DocRelay request is designed to work. Your team sets it up once; the recipient only ever sees what is relevant to them.",
    },
    steps: [
      {
        label: "Step 1",
        title: "Build the request",
        body: "Start from a template or a blank checklist. Each item can be a file, a short or long answer, a number, a date or a choice.",
        points: [
          "Mark each item as required or optional",
          "Add instructions and accepted file types",
          "Set a due date and a responsible colleague",
          "Send to one recipient or to many at once",
        ],
      },
      {
        label: "Step 2",
        title: "The recipient uploads",
        body: "The recipient receives an email with a personal link. It opens only their request, on any device, without creating an account.",
        points: [
          "A clear list of what is asked and why",
          "Upload from files or the phone camera",
          "Progress is saved; they can return to finish",
          "Optional email code for sensitive requests",
        ],
      },
      {
        label: "Step 3",
        title: "Review, remind, complete",
        body: "Files are designed to be checked for safety before your team can open them. You then review each item, and DocRelay is designed to handle the follow-up.",
        points: [
          "Accept, or reject with a reason the recipient sees",
          "Corrected files arrive as a new version",
          "Reminders mention only what is still open",
          "Export the accepted files when you are done",
        ],
      },
    ],
    roles: {
      heading: "Designed for both sides of the request",
      items: [
        { title: "For your team", body: "One place to see what was asked, what arrived and what is blocking each request, without rebuilding the list from email." },
        { title: "For recipients", body: "No new account and no guessing. A single page tells them what is needed, what was accepted and what needs another try." },
      ],
    },
    reminders: {
      heading: "Reminders that respect people's time",
      body: "The planned default sends a reminder before the due date, on the day and after it. You can change that schedule. Reminders are designed to stop once a request is completed or cancelled, and never to request items that are waiting for your review.",
    },
  },
  useCases: {
    hero: {
      eyebrow: "Use cases",
      title: "Every team that collects documents has the same problem.",
      lead: "DocRelay uses one sector-neutral workflow. These examples show how different teams could set up their requests; there are no industry-specific modules.",
    },
    documentsLabel: "Example requests",
    items: [
      { title: "Accounting and bookkeeping", who: "Firms collecting monthly and year-end records from clients.", documents: ["Bank statements", "Invoices and receipts", "Payroll summaries"] },
      { title: "Legal services", who: "Practices gathering evidence and identity documents for a matter.", documents: ["Identity documents", "Signed engagement letters", "Supporting evidence"] },
      { title: "HR and onboarding", who: "People teams preparing contracts and records for new hires.", documents: ["Signed contract", "Diploma copies", "Bank details form"] },
      { title: "Supplier management", who: "Procurement teams qualifying and renewing vendors.", documents: ["Tax certificate", "Insurance certificate", "Quality documents"] },
      { title: "Real estate and rentals", who: "Agencies and managers checking tenants and buyers.", documents: ["Proof of income", "Identity documents", "Guarantor forms"] },
      { title: "Visa and relocation", who: "Advisers preparing applications on behalf of clients.", documents: ["Passport copy", "Photographs", "Invitation letters"] },
      { title: "Education and admissions", who: "Schools and programmes assembling application files.", documents: ["Transcripts", "Reference letters", "Language certificates"] },
      { title: "Insurance", who: "Agents and claim handlers collecting supporting documents.", documents: ["Claim forms", "Photos of damage", "Repair estimates"] },
    ],
    closing: {
      heading: "Your process looks different?",
      body: "If you request documents from other people, the same steps apply. Once the early access list opens, you will be able to tell us about your process.",
    },
  },
  security: {
    hero: {
      eyebrow: "Security approach",
      title: "Built for documents people would rather not email.",
      lead: "Passports, contracts, invoices, bank letters: the files DocRelay is designed for are often sensitive. Here is how we are designing for that, and what is not done yet.",
    },
    status: {
      title: "Current status",
      body: "DocRelay is in development. The measures below describe the product's design. They have not yet been independently audited or tested, and no certification is held.",
    },
    principlesHeading: "How DocRelay is designed",
    principles: [
      { title: "Workspace isolation", body: "Each organisation is to work in its own workspace. The design checks access on every request and separates data at the database level. Automated tests that try to cross that boundary are part of the plan." },
      { title: "Private file storage", body: "Files are to be stored in private, versioned storage, never in public buckets. Downloads are planned to use short-lived links, issued only after permission is checked again." },
      { title: "Scan before access", body: "Each upload is to be held back until its type is verified and it has been scanned for malware. Until then, the design allows nobody to preview or download it." },
      { title: "Scoped recipient links", body: "A recipient link is designed to open a single request. Links are planned to expire and be revocable, and sensitive requests could require a one-time email code." },
      { title: "Activity records", body: "Important actions such as invitations, uploads, reviews, downloads and role changes are planned to be recorded, without storing unnecessary personal data." },
      { title: "Data minimisation", body: "Emails are designed not to include document contents, and document names and email addresses are to be kept out of analytics. We do not plan to use customer documents to train AI models." },
    ],
    notClaimed: {
      heading: "What we do not claim",
      items: [
        "No independent security audit or penetration test has been completed.",
        "DocRelay holds no security certification.",
        "Conformity with KVKK, GDPR or other regulations has not yet been independently assessed.",
        "The hosting region and data retention defaults are still being decided.",
      ],
    },
    contact: {
      heading: "Reporting a security concern",
      body: "A dedicated security contact and disclosure process will be published before public launch.",
    },
  },
  earlyAccess: {
    hero: {
      eyebrow: "Early access",
      title: "Help shape DocRelay before it launches.",
      lead: "We are looking for teams who collect documents every week and want to try DocRelay early and tell us what works.",
    },
    benefits: {
      heading: "What joining could mean once the list opens",
      lead: "Plans may change. Nothing below is a promise or an entitlement.",
      items: [
        "We may invite listed teams first when beta access opens.",
        "You may be asked for feedback that shapes the product.",
        "We may share progress updates, if you opt in to them.",
      ],
    },
    privacy: {
      heading: "About your data",
      items: [
        "This form is a preview. Nothing is sent or stored.",
        "Real registration opens only after our privacy notice and data processing have been reviewed.",
        "Product update emails will always be a separate, optional choice.",
      ],
    },
  },
  founding: {
    eyebrow: "Founding customers",
    heading: "Explore our founding customer programme",
    body: "DocRelay is being built to help businesses request, collect and review documents in one place. We plan to open a founding customer programme when beta access is ready. Registration is not open yet: the form on this site is an interactive preview only.",
    cta: "Preview the early-access form",
    previewStatus: "What you enter in the preview is not sent or stored.",
    disclaimer: "No payment is collected now. Joining does not guarantee access or discounts.",
  },
  form: {
    heading: "Early-access form preview",
    previewBanner: "Preview form: entries are checked in your browser but not sent or stored.",
    optional: "optional",
    required: "required",
    fields: {
      email: { label: "Work email", hint: "Once registration is live, this would be used to contact you about early access, and for product updates only if you opt in below." },
      organization: { label: "Organisation" },
      country: { label: "Country" },
      role: { label: "Your role" },
      useCase: { label: "Which documents do you collect?", hint: "Describe the process, not the people. Please do not include personal or confidential details." },
      consent: { label: "Send me occasional product updates by email.", hint: "Separate and optional. Every update email would include a way to unsubscribe." },
      website: { label: "Leave this field empty" },
    },
    submit: "Check my entry (preview, nothing is sent)",
    submitting: "Checking…",
    errors: {
      summaryTitle: "Please fix the following:",
      required: "Enter your work email.",
      invalidEmail: "Enter an email address in the format name@example.com.",
      tooLong: "Use {max} characters or fewer.",
      rejected: "This entry could not be accepted. Please try again.",
    },
    success: {
      title: "Preview complete: nothing was submitted",
      body: "Your entry passed validation, but it was not sent or stored. Early access registration will open after our privacy review.",
      reset: "Start again",
    },
    privacyNote: "Privacy notice and data controller details: in preparation, published before any real data is collected.",
  },
  footer: {
    tagline: "Request, collect, review and follow up on documents in one place.",
    status: "In development. DocRelay is a working name.",
    productHeading: "Product",
    companyHeading: "Information",
    privacy: "Privacy notice: in preparation",
    legal: "No payment is collected on this site.",
    preview: "Preview build, not indexed by search engines.",
  },
  notFound: {
    title: "Page not found",
    body: "The page you are looking for does not exist or has moved.",
    back: "Back to the home page",
  },
};

export type Dictionary = typeof en;
export default en;
