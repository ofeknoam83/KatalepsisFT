# Transaction and address screening (KYT): plan to build it and to demo it

Written 8 December 2026 against commit `32d3f53`. This is a plan only; nothing in it is built yet.

The owner's brief: screening "like Chainalysis", against a real provider's sandbox, with a flow that is easy to show
in a demo.

KYT (know your transaction) answers one question about coins that reach or leave an account: where did they come
from or go to, and may the fund deal with that source? A screening provider traces the coins on chain and answers
with a risk level, the kinds of source involved (sanctioned, stolen, mixer, scam, darknet market) and how much of the
money is tied to each. The same providers also screen a single address before anything is sent to it.

Standings used below are those of `docs/system-architecture.md`: **Implemented**, **Specified**, **Proposed**,
**Needs validation**. Everything here is **Proposed** unless marked otherwise.

## 1. What the system already has that this builds on

| Piece | Where | What it gives screening |
|---|---|---|
| Wallets connected by address on seven EVM chains, Solana, Bitcoin and Tron | `src/KatalepsisFT.Venues/Chains/WalletAdapters.cs` | Addresses that belong to managers, already stored. They can be screened the day the feature exists, with no new data |
| Deposits and withdrawals read from every venue every ten minutes | `IVenueAdapter.GetTransfersAsync`, `ConnectionSyncService.ReadTransfersAsync` | The stream of movements to screen. **Gap:** only the venue's id, time, asset and quantity are kept (`VenueTransfer`); the transaction hash, network and address are dropped |
| Alerts with a workflow: acknowledge, assign, comment, snooze, resolve, with history | `src/KatalepsisFT.Application/Alerts/` | A flagged screening becomes an alert in the inbox people already use |
| Audit trail with CSV export | `src/KatalepsisFT.Web/Audit/Audit.cs` | Every check and every review decision is on the record |
| Narrow contracts per outside system, tested on recorded answers | `IVenueAdapter`, `IOrderGateway` | The pattern for a provider: one contract, one adapter per provider, no provider-specific code elsewhere |
| A demo script with numbered steps | `docs/demo-guide.pdf` | Step 14, "Connect its accounts", is where screening naturally appears |

Two things the system does not have: on-chain transfer history for wallets (an open item in `docs/plan.md` phase 9),
and any way to move coins. Trading keys cannot withdraw. So screening here **informs and alerts; it never blocks a
transfer**, because the system never makes one.

## 2. Providers: what was checked on 8 December 2026

"Sandbox" turned out to be the hard part. No provider checked offers a test key without talking to its sales or
account team.

| Provider | API documentation | Sandbox or test access | Fit |
|---|---|---|---|
| **Chainalysis** (KYT and Address Screening) | Not readable from here: `docs.chainalysis.com` now redirects to `support.chainalysis.com`, which refused the request. The public site offers only "Request a demo" | A third party's guide (Ledger Enterprise) speaks of "a KYT instance, either sandbox or primary", so one appears to exist for customers. Not confirmed by Chainalysis' own pages | The reference product, and the one the owner named. Transfers are registered under a user id, which maps to a manager |
| **Elliptic** | Public. Wallet: `POST /v2/wallet/synchronous`. Transaction: `POST /v2/analyses/synchronous`. Answers carry a risk score, categories, one-hop and multi-hop exposure in percent and USD, and sanctions-list entries | None stated. Keys come from a customer success manager; the first "test request" in their guide goes to the live service | Best documented, and it answers in one call, which suits a live demo |
| **TRM Labs** | Behind a login, except a free sanctions service obtained by form | None stated | Its public sanctions endpoint answered from here without a key (below) |
| **Sumsub** | Public | A sandbox switch exists; access is requested through an account manager | Poor: each transaction must belong to an identity-checked applicant, and the fund has none |

Free sources that need no contract, each **called from this environment today**:

- **OFAC's own list** (`treasury.gov/ofac/downloads/sdn.csv`): downloaded; it carries listed addresses for 16
  currencies, among them 262 Bitcoin, 99 Tron, 91 Ethereum and 43 USDT entries.
- **The on-chain sanctions list contract** at `0x40C5…C8fb` (Chainalysis' free list, by my recollection; the
  publisher is not confirmed), asked through the public nodes the system already uses:
  it answered "listed" for a known listed address and "not listed" for a clean one on Ethereum, and "listed" on BNB
  Chain, Arbitrum, Optimism, Polygon and Avalanche. On Base the call came back empty, so it is not relied on there.
- **TRM's public sanctions endpoint**: answered correctly for one listed and one clean address without a key. Its
  terms and limits are not known; TRM's documentation says access is by form.

These three say only whether an address **is itself listed**. They do not trace coins, score risk or name
categories. That is what a paid provider adds, and it is why the brief asks for one.

## 3. Recommendation

1. **Ask Chainalysis for API sandbox access now, and Elliptic in parallel as the fallback.** This is the one step
   only the owner can take, and its waiting time is unknown, so it starts first. What to ask for is in section 8.
2. **Build the provider slot and the screens at once, without waiting for the key.** The first provider behind the
   slot is the free sanctions sources above: real answers about real addresses, so every screen, alert and review
   step can be built, tested and shown.
3. **Add the Chainalysis adapter the day sandbox access arrives.** It is written against their documentation and
   recorded answers, then run against the sandbox. From then on the demo shows Chainalysis' risk levels and
   exposure, with a "sandbox" tag beside the provider's name.

The demo is therefore never blocked by the provider's sales process, and nothing invented is ever presented as a
provider's answer.

## 4. The flows

Three flows, in the order they are built. The first two are the demo.

**A. Check an address.** A person pastes an address and picks its chain, or the system does it by itself for every
wallet a manager connects: once when the wallet is added, then daily. The answer is a risk level, whether it is
sanctioned and on which list, and the exposure by category. Needs no new data: the addresses are already stored.

**B. Check a transfer.** A person pastes a transaction hash and the receiving address. The provider traces where
the coins came from and answers in the same shape. This is the provider's core product and the strongest moment of
a demo, and it works on any public transaction.

**C. Screen every movement automatically.** Each deposit and withdrawal read from a venue, and each transfer in or
out of a connected wallet, is screened without anyone asking. This needs the transfer records to carry their hash,
network and address first (phase 4).

For all three, whatever the provider:

- **A check that failed is "could not screen", never "clear".** The same rule as "a failed read is never an empty
  book" (`docs/architecture.md` §4).
- **A result names its source and its time**, and says "sandbox" when that is where it came from.
- **A flagged result opens a review**: open, then cleared with a reason, or escalated. Each step records who and
  when, and is written to the audit trail.
- **Only addresses, hashes and a number for the manager go to the provider.** No manager or fund names.

## 5. Phases

| # | Phase | What the user gets | Size | Needs the provider key |
|---|---|---|---|---|
| 1 | Screening slot, address check, Compliance tab | Flow A, on real sanctions lists; wallet risk on Connections | Medium | No |
| 2 | Transfer check, review, alerts | Flow B; a flagged check becomes an alert with a review and a record | Medium | No |
| 3 | Chainalysis in its sandbox | Risk levels, categories and exposure from the provider in both flows | Medium | **Yes** |
| 4 | Automatic screening of transfers | Flow C for venue deposits and withdrawals, then wallets | Large | No, but far more useful with it |
| 5 | Demo guide and screening report | The new demo steps with screenshots; a register to export | Small | No |

Phases 1 and 2 make a demo possible. Phase 3 can be taken at any point after phase 1, whenever the key arrives.

### Phase 1 — Screening slot, address check, Compliance tab

- **Contract** `IScreeningProvider` in `KatalepsisFT.Application`: screen an address, screen a transfer, say which
  chains it covers. It returns a complete answer or throws; there is no partial answer.
- **First provider: sanctions lists.** OFAC's file is loaded daily by the core worker into a table; EVM addresses
  are also asked of the on-chain list. Its answers are "listed, on this list, since this date" or "not on these
  lists", and it says plainly that it does not trace coins.
- **Table `screenings`**: fund, manager (optional), kind (address or transfer), chain, address, hash, provider, the
  provider's own reference, state (pending, clear, flagged, could not screen), risk level, sanctioned, exposure by
  category, who asked, when, and the reason when it could not be screened. Migrations only add, as required by
  `docs/system-architecture.md` §6.3.
- **Automatic check of connected wallets**: when a wallet connection is saved, and daily. The Connections tab shows
  the result beside each wallet.
- **A Compliance tab on the fund**: tiles (checked, flagged, waiting for review, could not screen), a "Check an
  address" box, and the list of checks with a detail panel.
- A mockup is drawn in `docs/mockups/` before the screens are built, as for the parity plan.

**Done when.** Adding a wallet shows its screening result within seconds; pasting a listed address returns
"sanctioned" with the list and date; pasting a clean one returns "not on these lists"; with the outside source
unreachable the result reads "could not screen".

### Phase 2 — Transfer check, review, alerts

- **Check a transfer** by hash and receiving address. With the sanctions-list provider, the sender is read from the
  chain through the public nodes and matched against the lists: a direct match only.
- **Review** on every flagged check: assign, comment, clear with a reason, escalate; history kept as for alerts.
- **A new alert measure**, "flagged checks waiting for review", on a fund, a sleeve or a manager, with a seeded
  critical rule at "above zero". It appears in the existing inbox and alert strip.
- **Audit**: every check asked for by a person and every review decision carries `[Audit]`.
- **Re-screening**: when the lists change, addresses already checked are matched again, so an address listed next
  month flags a check made today.

**Done when.** A flagged check raises one alert, the alert closes when the check is cleared or escalated, and the
audit page shows who decided what.

### Phase 3 — Chainalysis in its sandbox

- An adapter behind the contract, in the style of the venue adapters: signed calls, every failure classified, tests
  on recorded answers, and a live check against the sandbox enabled by a setting, like `LIVE_VENUE_CHECKS`.
- The key is a Render secret in the group the web service and monitoring workers already share. It is never
  returned by the API and never logged.
- Screens gain what the provider returns: risk level, categories, direct and indirect exposure. The sanctions-list
  result stays beside it as a second opinion.
- If the provider answers after a delay and not in the same call, the check shows "screening…" and completes by
  itself.

What I expect the Chainalysis calls to be, **from memory and not confirmed** because their documentation could not
be read: transfers registered under a user id with network, asset, hash and output address, then read back for
exposure and alerts; addresses registered and then read back with a risk level of Low, Medium, High or Severe. This
is checked against their documentation on day one of the phase. If Elliptic's key arrives first, its adapter is the
same work against the calls in section 2.

**Done when.** The same address and the same transaction checked in phases 1 and 2 return the provider's result
from its sandbox, tagged as sandbox, and a provider outage shows as "could not screen".

**Needs validation, by nature:** what a sandbox returns for a real address. Some return real analysis, others fixed
answers for given test values. The demo's exact addresses and hashes are chosen after the first sandbox call.

### Phase 4 — Automatic screening of transfers

- `VenueTransfer` gains the hash, the network and the address; each venue adapter fills what its venue supplies. A
  table `transfers` keeps them. The cash flows that protect performance figures are unchanged.
- The core worker screens each new transfer once, and again when the lists change.
- **Wallets**: reading an address's history needs a source per chain. For Bitcoin, Tron and Solana the services
  already used for balances are expected to serve it too; that is checked at the start of the phase. The EVM chains
  need an indexing provider, which is a decision of its own (section 8).
  Reading wallet transfers also closes the open item that they show today as profit or loss.

**Done when.** A deposit in a venue's recorded answer appears on the Compliance tab with its hash and a result, with
no one having asked.

### Phase 5 — Demo guide and screening report

- The demo steps of section 6 added to `docs/demo-guide.pdf` with screenshots.
- A screening register as CSV from the Compliance tab, in the manner of the breach register.

## 6. The demo

About four minutes, placed after step 14 of the current guide ("Connect its accounts"), on the SMA created in
step 13. Nothing in it is invented: every answer on screen comes from a real source, labelled.

| # | Screen | What to do | The point to land |
|---|---|---|---|
| 15 | Connections, the wallet just added | Point at the tag beside it: "Screened · not on sanctions lists" (after phase 3: "Low risk · Chainalysis sandbox") | Every wallet is screened the moment it is connected |
| 16 | Compliance tab → Check an address | Paste an address from OFAC's public list. The answer arrives within seconds: sanctioned, the list, the date | A question that takes an analyst a login and a form takes one box here |
| 17 | Compliance tab → Check a transfer | Paste a public transaction hash chosen beforehand. After phase 3: the exposure by category, direct and indirect | Where the coins came from, before they are accepted |
| 18 | The flagged check → Review | Assign it, add a comment, escalate | A flag has an owner and a history |
| 19 | Alerts, then Audit trail | Show the alert it raised, then the record of the review | The same inbox and the same record as everything else in the system |

**If they ask.**

- *Does it stop a transfer?* No. The system cannot move coins. It tells you before you accept or send.
- *Is this Chainalysis?* Before phase 3: "these are public sanctions lists; Chainalysis plugs into this slot and we
  are waiting for sandbox access." After: "yes, their sandbox."
- *Is "not on these lists" the same as low risk?* No, and the screen says so. Tracing is the provider's work.
- *Which chains?* The ones the provider covers; each result names its chain.

**Before the meeting**, added to the guide's checklist: run both checks once and confirm they answer; keep the
address and the hash in a note ready to paste.

## 7. Not verified

- Chainalysis' API calls, sandbox behaviour, covered chains, limits and price: nothing of theirs could be read.
- Whether any provider's sandbox analyses real addresses or returns fixed answers.
- Elliptic's request fields were read from a shortened copy of its specification and need checking in full.
- TRM's terms for the public sanctions endpoint.
- Why the on-chain list is empty on Base.
- Which lists besides OFAC's the fund must screen against (EU, UK, UN), and whether they publish addresses. This is
  a question for the fund's compliance officer or counsel, as is every threshold in this plan.

## 8. Decisions and steps for the owner

| # | What | My proposal |
|---|---|---|
| 1 | **Request sandbox access.** Ask Chainalysis for: an API key for a KYT sandbox and for address screening; whether the sandbox analyses real addresses or test values; the chains covered; request limits; whether results come at once or after a delay. The same to Elliptic | Both, today; this is the longest wait in the plan |
| 2 | Build phases 1 and 2 without waiting for the key | Yes |
| 3 | Who may review a flagged check | Admins at first; a separate Compliance role only if a reviewer should not also be able to change keys and limits |
| 4 | Whether a listed address may be saved as a wallet of the demo SMA, or only pasted into the check box | Check box only: nothing listed is stored against a manager, even an invented one |
| 5 | The indexing provider for EVM wallet history (phase 4) | Decide when phase 4 starts |
| 6 | Whether a risk profile of each held token is also wanted | Not in this plan; it is a different product from transaction screening and would be planned separately |
