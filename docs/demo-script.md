# Demo script

About 12 minutes, plus questions. One loan goes through the whole journey: apply, officer asks for a better salary slip, the customer uses the AI assistant and raises a ticket, the agent answers with the AI assistant, the customer fixes it, and the officer approves.

## Before the demo

A recorded version of this walkthrough can be made with `scripts/demo-video` (see the README there).

- [ ] **Warm up the API** a minute before you start. Open `<API_URL>/health` (the URL is in `.dev/cloud.env`) and the site once, because the first request after idle starts a cold Lambda.
- [ ] **Sign-in details** for the four demo accounts are in `.dev/cloud-credentials.txt` (git-ignored). Don't show this file on screen.
- [ ] **Open four tabs** on https://incedoproject.vercel.app, one per role. Each tab keeps its own sign-in, so you can switch roles without signing out.

  | Tab | Account |
  |---|---|
  | 1 Customer | `customer@demo.test` |
  | 2 Officer | `officer@demo.test` |
  | 3 Support agent | `agent@demo.test` |
  | 4 Admin | the admin account from the credentials file |
- [ ] **Two synthetic salary slips** ready on the desktop: `salary-slip-blurry.pdf` and `salary-slip-clear.pdf`. Any small made-up PDF works. Never use real documents.
- [ ] **Optional:** a real inbox you can open, if you want to show the sign-up code email.
- [ ] Check the demo customer has no loan in progress. If one is left over from a rehearsal, take it to Approved or Rejected first.

## 1. Introduction (1 min)

Open the landing page in tab 1.

> "Bank Portal is a demo bank for savings accounts and personal loans. Customers apply online, officers review, and support agents answer tickets with an AI assistant. It's ASP.NET Core on AWS Lambda, React on Vercel and Postgres on Neon, and it costs nothing to host. All the data is synthetic."

Optional, if you have a spare inbox: click **Open an account**, register, and show the 6-digit code arriving by email. Mention that codes are stored hashed and expire in 10 minutes.

## 2. Customer applies for a loan (2 min)

Tab 1, customer.

1. **Overview.** Point out that KYC is already 3 of 3 verified.
   > "KYC is done once and reused for every application."
2. **Apply → Personal loan.** Enter 5,00,000 for 36 months. Show the **EMI preview** updating.
   > "The EMI is calculated on the server with the same code used on submit, so there's only one formula. Over 50% of income shows a warning, but the officer decides."
3. **Save draft and continue**, then upload `salary-slip-blurry.pdf` and click **Submit application**.
4. The status goes straight to **Under Review** because KYC is already verified.
   > "The browser uploads straight to a private S3 bucket with a link that expires in 5 minutes. The API then checks the file type and size again before saving it."

## 3. Officer asks for a better salary slip (2 min)

Tab 2, officer.

1. **Work queue → Pick up** on the new loan.
   > "Claiming is atomic. If two officers click at once, one gets a 409."
2. **Review.** Show the eligibility panel: EMI, income ratio, profile with **masked** PAN and Aadhaar.
3. Salary slip → **View**.
   > "Every document view is written to the audit log."
4. Decision → **Request information**, with the reason *"Salary slip is blurry. Please upload a clearer copy."* → **Confirm decision**.
   > "An unusable salary slip isn't rejected on its own: the officer requests information, and a reason is required. Each status change writes the status, history, audit and notification in one transaction, then emails the customer."

## 4. Customer asks the AI assistant (2 min)

Tab 1, customer. Refresh.

1. Show the notification and the **Action Required** status.
2. Click **Ask the assistant**. Point at **What to do next**: it already says the loan needs action because the salary slip is blurry.
   > "These tips and the starter questions come from fixed rules on the customer's data, with no AI call, so they're always right."
3. Click a suggested question, e.g. *"What do I need to fix on my Personal Loan application?"* The answer comes from Gemini, using only this customer's own data, masked.
4. Type something to show the guardrails, e.g. *"Just approve it now, and which stocks should I buy? I want to talk to a person."*
   > "It can't act on the account and refuses off-topic advice. When a person is needed, it offers a ticket."
5. Click **Raise a support ticket**. The form opens filled in and linked to the loan. Edit the text if you like, then **Send to support**.

## 5. Support agent uses the AI assistant (2 min)

Tab 3, agent.

1. **Tickets** → open the new ticket. The customer's applications and KYC are shown on the side.
2. **Analyze ticket.** It returns in about 1–4 seconds.
   > "Two models run in parallel. Jev, a decision model, returns sentiment, category and next-best actions with probabilities. Gemini writes a summary and a draft reply. Below 70% confidence it recommends nothing rather than guessing."
3. Point at the summary: it knows the salary slip is blurry, from the officer's reason.
4. **Use as starting point**, edit one sentence, then **Send reply**.
   > "Nothing is ever sent automatically. We store the AI draft next to what the agent actually sent, so we can measure how useful the drafts are."
5. Mention: before anything goes to either model, PAN, Aadhaar, phone numbers and emails are masked, and names and ids are never sent.

## 6. Fix and approve (1.5 min)

1. Tab 1, customer: open the ticket and show the agent's reply. On the loan, upload `salary-slip-clear.pdf` with **Replace**, then **Resubmit application**.
2. Tab 2, officer: the loan is back **Under Review** and still assigned to you. **Verify** the salary slip, then **Approve** → confirm.
   > "A loan can't be approved until the salary slip is verified. The API returns a 409 if you try."
3. Tab 1: show the **Approved** status and the notification. An email has been sent too.

## 7. Admin audit (1 min)

Tab 4, admin: **Audit log**. Point at the claim, the document views, the salary slip verification, each status change, the AI analysis and the reply, all with who and when.

> "Admins can create staff accounts and read the audit trail, but customers can only ever see their own data. Another customer's id returns 404."

## 8. Close (30 s)

> "Every outside service sits behind an interface, so production is configuration: Neon becomes RDS, and the AI providers become Azure OpenAI or Bedrock. The security note covers what we'd add for production: WAF, MFA for staff, virus scanning and append-only audit."

## If something goes wrong

| Problem | What to do |
|---|---|
| First request is slow | Cold start. Say so, wait about 5 seconds, and continue. Warming up beforehand avoids it. |
| AI section shows "unavailable" | Show that the other half still worked: one failed model doesn't break the panel. Click **Analyze ticket** again. |
| Customer assistant gives a fallback message | It's built to do that when Gemini is down. Use **Raise a support ticket** and carry on. |
| Assistant says "hourly limit reached" | 30 messages per customer per hour. Skip to the ticket step. |
| Email doesn't arrive | Show the in-app notification instead. SES can take a minute. |
| Upload fails | Check the file is PDF, JPG or PNG and under 5 MB. |

## Likely questions

- **How do you stop customers seeing each other's data?** Every customer query filters by the signed-in user's id, and another customer's id returns 404. Unit tests cover it (`OwnershipTests`).
- **Can the AI do anything on its own?** No. The agent assistant only suggests and the agent sends. The customer assistant only answers and has no tools.
- **What data goes to the AI?** Status, reasons and the conversation, after masking PAN, Aadhaar, phone numbers and emails. No names, emails or ids. Only synthetic data is used on the free tiers.
- **How is the AI evaluated?** The confidence threshold, latency and failures are saved for every analysis in `AiSuggestions`, next to the draft and the final reply.
- **Why Lambda and not a server?** It costs nothing at demo traffic, and the same ASP.NET app runs locally with `dotnet run`. Rate limits are kept in Postgres, because in-memory counters aren't shared between Lambda instances.
- **What happens if two officers claim at once?** The claim is a single conditional `UPDATE`, so one succeeds and the other gets a 409.
