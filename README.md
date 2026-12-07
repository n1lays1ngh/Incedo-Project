# Bank Portal

A banking web app for savings account and loan applications, with customer, officer, support agent, and admin roles.
Support agents get an AI assistant for tickets, and customers get an AI assistant chat for questions about their own applications.

## Documentation

- [Architecture](docs/architecture.md): system diagram, layers, status flow, AI flows
- [Security note](docs/security.md): authentication, data protection, AI safeguards, known gaps
- [API reference](docs/api.md): every endpoint, role and error code
- [Deploy](docs/deploy.md): AWS, Neon, GitHub Actions and Vercel setup
- [Demo script](docs/demo-script.md): 12-minute walkthrough with talking points and fallbacks

## Stack

React + TypeScript (Vite), ASP.NET Core on .NET 10, EF Core, and PostgreSQL.
Production targets are Vercel, AWS Lambda, Neon, S3, and SES.

## Local setup

Requires the .NET 10 SDK, Node 22, and Homebrew `postgresql@17`.

```bash
./scripts/dev-setup.sh
```

This starts a local database on port 5433, generates secrets into `dotnet user-secrets`, applies migrations, and seeds synthetic users.
Sign-in details are written to `.dev/seed-credentials.txt`, which git ignores.

## Run

```bash
./scripts/dev-api.sh
```

```bash
npm --prefix web run dev
```

- Web: http://localhost:5173
- API docs: http://localhost:5080/swagger

Locally, S3 and SES are replaced by development-only adapters.
Uploads go to `api/Bank.Api/.dev/storage`, and emails, including signup codes, go to `api/Bank.Api/.dev/outbox.log`.
The API refuses to start with these adapters outside Development.

## Tests

```bash
dotnet test api/Bank.sln
```

## Deploy

See [docs/deploy.md](docs/deploy.md). Two scripts create the AWS resources and prepare the Neon database. GitHub Actions deploys the API on every push to `main`, and Vercel deploys the web app.

## AI support assistant

On a ticket, the support agent clicks **Analyze ticket** (`POST /agent/tickets/{id}/analyze`). The API then:

1. Loads the conversation plus the customer's application and KYC status, and masks PAN, Aadhaar, email and phone numbers. No names or ids are sent.
2. Calls two models in parallel, each with a timeout and one retry:
   - **Jev** (`IDecisionModel`, `/v1/decisions` on AICredits or Vercel AI Gateway) answers typed questions: sentiment, category, and a yes/no probability for each next-best action.
   - **Gemini Flash-Lite** (`ILlmClient`) writes a 2–3 sentence summary and a draft reply as structured JSON.
3. Applies the confidence rule. If the category or every action is below 0.7, it returns `lowConfidence` and no recommendation.
4. Saves the result to `AiSuggestions`, including latency and which section failed. If one model fails, the other's result is still returned.

The agent can copy the draft into the reply box, edit it, and send it. Nothing is sent automatically. The sent text is saved as `FinalReply` next to `DraftReply`.

Keys are never committed. To store them, use hidden input:

```bash
./scripts/ai-keys.sh local
```

```bash
./scripts/ai-keys.sh cloud
```

`DECISION_PROVIDER` sets who answers the decisions:
- `cloudflare` (the default): Jev on Cloudflare Workers AI, using a Cloudflare Account ID and a Workers AI API token. Covered by Workers AI's daily free allowance.
- `aicredits`: Jev through AICredits (aicredits.in), billed in INR, using an AICredits API key. Sends TypeSafe's native request format (`Jev:Format=native`).
- `jev`: Jev on Vercel AI Gateway. Needs paid gateway credit.
- `gemini`: the Gemini fallback. Needs no extra key.

The summary and draft reply always use Gemini.
Only synthetic data should be used with the free-tier models.

To see why a provider rejects a request, set `Ai:LogProviderErrors=true` locally. The provider's error message is then logged. It is off by default because providers can echo request content in error messages.

## Customer assistant

Signed-in customers see an **Ask the assistant** button on every page. It opens a chat that:

- Shows a greeting, "what to do next" tips and three starter questions (`GET /assistant/start`). These come from fixed rules on the customer's status, so they cost nothing and are always correct.
- Answers questions with Gemini (`POST /assistant/chat`). It uses how the portal works, the two products, and the customer's own applications, officer reasons, salary slip and KYC status. Each answer comes with 2–3 suggested follow-up questions.
- Offers **Raise a support ticket** when a person should look at it. This fills in the ticket form, linked to the right application, and the customer still sends it themselves.

Safeguards:
- It only answers and cannot act. It cannot approve, submit, change or upload anything.
- It sees only the signed-in customer's own data, and no names or ids. PAN, Aadhaar, phone numbers and emails are masked in what is sent and in the answer.
- Customer messages are treated as questions, not instructions. It declines off-topic requests such as investment advice.
- Each customer gets 30 messages per hour. This is counted from the audit log, so it holds across Lambda instances.
- The conversation stays in the browser. Only an audit row is stored, with no message text.
- If Gemini fails, it gives a fixed fallback message with a ticket button instead of an error.

