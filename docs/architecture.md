# Architecture

Bank Portal is a demo banking web app. Customers apply for a savings account or a personal loan, bank officers review and decide, and support agents answer tickets with help from an AI assistant. Customers also have an AI assistant chat for questions about their own applications.

It runs at $0 hosting cost on free tiers.

## System diagram

```mermaid
flowchart LR
    subgraph Browser
        W["React + TypeScript app<br/>(Vercel)"]
    end

    subgraph AWS["AWS (ap-southeast-1)"]
        L["ASP.NET Core API<br/>.NET 10 on Lambda<br/>(function URL)"]
        S3[("S3 bucket<br/>KYC documents, private")]
        SES["SES<br/>email"]
        SSM["SSM Parameter Store<br/>secrets"]
    end

    DB[("Neon Postgres<br/>EF Core")]
    JEV["Jev decision model<br/>(TypeSafe, via AICredits)"]
    GEM["Gemini Flash-Lite<br/>(Google AI Studio)"]

    W -- "HTTPS + JWT" --> L
    W -- "presigned PUT / GET<br/>(5 min links)" --> S3
    L --> DB
    L -- "presign, HEAD check" --> S3
    L -- "status emails, sign-up code" --> SES
    L -- "read at cold start" --> SSM
    L -- "masked text only" --> JEV
    L -- "masked text only" --> GEM
```

| Part | Technology | Why |
|---|---|---|
| Web | React 19 + TypeScript (Vite) on Vercel Hobby | One app with role-based routes. Deployed from Git on every push to `main`. |
| API | ASP.NET Core Web API, .NET 10, on AWS Lambda (`dotnet10`, arm64, 1024 MB) | One line in `Program.cs` (`AddAWSLambdaHosting`) makes the same app run on Lambda and locally with `dotnet run`. |
| Database | Neon serverless Postgres, EF Core + Npgsql | Free plan. The pooled connection is used by the app, the direct one only for migrations. |
| Files | S3, private, Block Public Access on | The browser uploads directly with a presigned URL, so files never pass through Lambda. |
| Email | SES | Sign-up codes and status-change emails. Production access granted. |
| Secrets | SSM Parameter Store (SecureString) | Loaded into configuration at startup. Locally `dotnet user-secrets`. |
| AI decisions | Jev `typesafe/jev-1.14` via AICredits | Typed answers with probabilities: sentiment, category, next-best actions. |
| AI writing | Gemini Flash-Lite (free tier) | Ticket summary, draft reply, customer assistant answers. Structured JSON output. |
| CI/CD | GitHub Actions (OIDC, no stored AWS keys) and Vercel Git integration | Push to `main` deploys both. |

## Code structure

Clean architecture. Dependencies point inward only.

```mermaid
flowchart LR
    Api["Bank.Api<br/>controllers, auth, hosting"] --> App["Bank.Application<br/>use cases, interfaces, DTOs"]
    App --> Dom["Bank.Domain<br/>entities, status rules, EMI, PII masking"]
    Infra["Bank.Infrastructure<br/>EF Core, S3, SES, AI clients"] --> App
    Api --> Infra
```

| Project | Contents | Rule |
|---|---|---|
| `Bank.Domain` | Entities, application state machine, EMI formula, KYC rules, PII masking, AI decision schema | No EF Core, AWS SDK or HTTP |
| `Bank.Application` | Use cases (`AuthService`, `ApplicationService`, `StatusService`, `OfficerService`, `KycService`, `TicketService`, `AiAssistService`, `CustomerAssistantService`), interfaces (`IStorage`, `IEmailSender`, `IDecisionModel`, `ILlmClient`, `ICustomerChatModel`) | Business rules live here and in Domain |
| `Bank.Infrastructure` | `AppDbContext` and migrations, S3 and SES adapters, password hashing and encryption, Jev and Gemini clients | Implements Application interfaces |
| `Bank.Api` | Thin controllers, JWT setup, global exception handler, Lambda hosting | Validate, call a use case, return the result |
| `Bank.Tests` | xUnit tests | Status rules, EMI, masking, ownership, both AI assistants |

Because every outside service sits behind an interface, swapping a provider is a configuration change:
Neon to RDS PostgreSQL by connection string, and Jev or Gemini to Azure OpenAI or Bedrock by adding one class.

## Roles

| Role | Can do | Can see |
|---|---|---|
| Customer | Profile, KYC upload, apply, track, tickets, assistant chat | Only their own data |
| Officer | Queue, claim, KYC verify/reject, approve / reject / request info | Submitted applications and KYC; every view is audited |
| Support agent | Ticket queue, AI analysis, reply, close | Tickets plus the customer's application and KYC status |
| Admin | Create staff accounts, read the audit log | Audit log |

The role is checked on every endpoint with `[Authorize(Roles = ...)]`. A fallback policy requires sign-in on anything not marked otherwise.

## Application status flow

Only `StatusService` changes `Application.Status`, through `BankApplication.ApplyTransition`, which enforces the allowed moves.

```mermaid
stateDiagram-v2
    [*] --> Draft
    Draft --> Submitted
    Submitted --> KycPending: KYC not verified
    Submitted --> UnderReview: KYC already verified
    KycPending --> KycVerified: last KYC document verified
    KycVerified --> UnderReview: same transaction
    UnderReview --> Approved
    UnderReview --> Rejected: reason required
    UnderReview --> ActionRequired: reason required
    ActionRequired --> Submitted: customer fixes and resubmits
    Approved --> [*]
    Rejected --> [*]
```

Each transition writes, in one database transaction, the new status, a status-history row, an audit row and an in-app notification. The email goes out after the commit, in the same request, because Lambda freezes between requests and background work would not run.

Other workflow rules:
- **Claim is atomic.** `UPDATE ... WHERE Id = @id AND AssignedOfficerId IS NULL`. Zero rows updated returns 409.
- **Only the assigned officer** can verify or reject that application's documents or decide it. Anyone else gets 403.
- **KYC belongs to the customer.** It is verified once and reused. When the last document is verified, all of that customer's `KycPending` applications move to `UnderReview` together.
- **The salary slip belongs to the loan.** A loan can't be submitted without one or approved until it is verified.
- **EMI** = P·r·(1+r)^n / ((1+r)^n − 1), calculated on the server. The live preview calls the same code. EMI above 50% of income shows a warning, and the officer decides.

## KYC upload flow

```mermaid
sequenceDiagram
    participant B as Browser
    participant A as API
    participant S as S3
    B->>A: POST /kyc/upload-url (type, content type, size)
    A->>A: Check PDF/JPG/PNG and ≤ 5 MB
    A-->>B: Presigned PUT (5 min, signs Content-Type and Content-Length)
    B->>S: PUT file
    B->>A: POST /kyc/documents (key)
    A->>S: HEAD object
    A->>A: Re-check type and size, save record, audit
```

## AI assistant for support agents

`POST /agent/tickets/{id}/analyze`, in `AiAssistService`:

1. Load the ticket thread and the customer's facts from `CustomerFacts`: each application's status, the officer's reason for a rejection or action-required decision, each loan's salary slip status, KYC document status, and which application the ticket is linked to.
2. Mask PII (PAN, Aadhaar, phone, email). Names and ids are never included.
3. Call two models in parallel with `Task.WhenAll`, each with a timeout (6 s and 10 s) and one retry:
   - **Jev** (`IDecisionModel`) answers typed questions: sentiment, category and a probability for each next-best action.
   - **Gemini** (`ILlmClient`) writes a 2–3 sentence summary and a draft reply.

   Each model's failure is captured separately, so the other's result is still returned.
4. **Confidence rule.** If the category or every action is below 0.7, the result is marked `lowConfidence` and nothing is recommended.
5. Save to `AiSuggestions` with latency and any failure, and write an audit row.
6. The agent edits the draft and sends it. The sent text is saved as `FinalReply` next to `DraftReply`. Nothing is sent automatically.

The decision provider is chosen by `Ai:DecisionProvider`: `jev` (AICredits or Vercel AI Gateway, set by `Jev:Format`), `cloudflare`, or `gemini` as a fallback.

## AI assistant for customers

A chat on every customer page, in `CustomerAssistantService`:

- `GET /assistant/start` returns a greeting, "what to do next" tips and three starter questions. These come from fixed rules on the customer's status, with no AI call.
- `POST /assistant/chat` sends the masked conversation and the customer's own facts to Gemini. The answer comes with 2–3 suggested follow-up questions and, when a person should look, an offer to raise a support ticket linked to the right application.
- It only answers. It has no tools and cannot act on the account. The conversation lives in the browser; only an audit row is stored.
- Limit: 30 messages per customer per hour, counted from the audit log.

## Running on Lambda

- **Configuration:** at cold start the app loads `/bank-portal/*` from SSM. Changing a setting means starting fresh instances, which `scripts/ai-keys.sh` does by changing an environment variable.
- **Rate limits** are stored in Postgres (`LoginAttempts`, audit rows), because in-memory counters are not shared between Lambda instances.
- **Idle connections:** Lambda freezes between requests, and Neon closes idle connections. `IdleConnectionGuard` clears the connection pool after 60 s of idle time, so the next request doesn't use a dead connection.
- **CORS** is configured in ASP.NET only. Function-URL CORS is off, because both together send duplicate headers.

## Production path (not built)

| Demo | Production |
|---|---|
| Neon free plan | RDS PostgreSQL, by connection string |
| Lambda function URL | API Gateway with WAF and custom domain |
| Jev via AICredits, Gemini free tier | Azure OpenAI or Bedrock behind the same interfaces, with a data-processing agreement |
| Synthetic data only | Real data only after a provider with zero data retention is in place |
