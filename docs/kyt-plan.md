# Transaction and address screening (KYT): plan to build it and to demo it

Written 8 December 2026 against commit `32d3f53`. Phases 1 and 2 were built the same day; what was built, how it
was checked and where it differs from the plan is in section 5. Phases 3 to 5 are still a plan.

**Decided by the owner on 8 December 2026:** no provider sandbox will be opened before the demo. The demo runs on
the sanctions lists; how is in `docs/kyt-report.md`. Sandbox access (section 8, row 1) is requested after it.

The owner's brief: screening "like Chainalysis", against a real provider's sandbox, with a flow that is easy to show
in a demo.

KYT (know your transaction) answers one question about coins that reach or leave an account: where did they come
from or go to, and may the fund deal with that source? A screening provider traces the coins on chain and answers
with a risk level, the kinds of source involved (sanctioned, stolen, mixer, scam, darknet market) and how much of the
money is tied to each. The same providers also screen a single address before anything is sent to it.

Standings used below are those of `docs/system-architecture.md`: **Implemented**, **Specified**, **Proposed**,
**Needs validation**. Phases 1 and 2 are **Implemented**; everything else here is **Proposed** unless marked
otherwise.

![The Compliance tab on a fund, with real answers from the sanctions lists](kyt-compliance-tab.png)

The Compliance tab as built, on the local demo fund with answers from the real sources. The drawing made before it
was built is `docs/mockups/7-compliance-screening.png`.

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

- **OFAC's own list** (`treasury.gov/ofac/downloads/sdn.csv` with `sdn_comments.csv`): downloaded. The two files
  must be read together, because a long entry continues in the second one; the first file alone gives about half
  the addresses. Together they carry 1,065 distinct listed addresses, among them 534 Bitcoin, 273 Tron, 124
  Ethereum and 94 USDT. The file names the listed party and the sanctions programme. It carries no listing date.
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

**A. Check an address.** A person pastes an address (its kind of chain is recognised from its form), or the system
does it by itself for every wallet a manager connects: once when the wallet is added, then daily. The answer is a risk level, whether it is
sanctioned and on which list, and the exposure by category. Needs no new data: the addresses are already stored.

**B. Check a transfer.** A person pastes a transaction hash. A tracing provider follows where the coins came from
and answers in the same shape; the sanctions-list provider built first matches every address in the transfer
against the lists. This is the provider's core product and the strongest moment of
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

| # | Phase | What the user gets | Size | Needs the provider key | Standing |
|---|---|---|---|---|---|
| 1 | Screening slot, address check, Compliance tab | Flow A, on real sanctions lists; wallet result on Connections | Medium | No | **Implemented** |
| 2 | Transfer check, review, alerts | Flow B; a flagged check becomes an alert with a review and a record | Medium | No | **Implemented** |
| 3 | Chainalysis in its sandbox | Risk levels, categories and exposure from the provider in both flows | Medium | **Yes** | Proposed |
| 4 | Automatic screening of transfers | Flow C for venue deposits and withdrawals, then wallets | Large | No, but far more useful with it | Proposed |
| 5 | Demo guide and screening report | The new demo steps with screenshots; a register to export | Small | No | Proposed |

Phases 1 and 2 make a demo possible. Phase 3 can be taken at any point, whenever the key arrives.

### Phases 1 and 2 as built

| Piece | Where |
|---|---|
| The provider contract: screen an address, screen a transfer, name the sources | `src/KatalepsisFT.Application/Screening/ScreeningContracts.cs` |
| The sanctions-list provider and its copy of OFAC's list | `src/KatalepsisFT.Application/Screening/SanctionsListScreening.cs` |
| Reading OFAC's files; asking the on-chain list; reading the addresses in a transfer | `src/KatalepsisFT.Venues/Screening/OfacSdnList.cs`, `ChainReader.cs` |
| Checks, review, alert, automatic wallet checks | `src/KatalepsisFT.Application/Screening/ScreeningService.cs` |
| API | `src/KatalepsisFT.Web/Screening/ScreeningController.cs` |
| Daily upkeep | `src/KatalepsisFT.Worker/ScreeningWorker.cs` (defi worker) |
| Compliance tab; result tag on Connections | `ClientApp/src/app/compliance/`, `funds/fund-connections.page.ts` |
| Tables `screening_checks`, `screening_actions`, `sanctioned_addresses`, `sanctions_lists` | migration `20261208200757_Screening` (adds only) |

**Seen working against the real sources**, from the application running in the build environment on 8 December
2026:

- OFAC's list loaded on the first check: 1,065 addresses.
- `0x098B716B8Aaf21512996dC57EB0615e2383E2f96` → "Sanctioned": listed by OFAC as Lazarus Group, programme DPRK3,
  and named by the on-chain list. A review opened and one critical alert appeared in the inbox.
- A clean Ethereum address → "Not listed".
- Bitcoin transfer `8425dc79625378ee7437b91771ad3aa237d6ccec566f8ad6c11121bee46660b7` → "Sanctioned": one of its
  addresses is listed by OFAC.
- One real transfer each on Ethereum, Base and Tron → "Not listed", with every address in the transfer shown.
  Read again on Ethereum after the rule on contract calls (below) was added: a plain send and a token transfer
  are read completely; a call of another contract is reported as not readable completely.
- A hash no chain knows → refused in a sentence, and nothing recorded.
- An Ethereum wallet and a Bitcoin wallet connected to a manager: each showed its result on Connections within
  one to five seconds.
- A flagged check escalated on screen: the alert closed, and the audit trail shows who escalated it.
- The defi worker reloaded the list and checked both wallets again.

"Could not screen" was exercised in tests only (68 of them, on recorded answers), since the sources were up.
Nothing has run on Render yet.

**Where the build differs from the plan below.**

- The chain is recognised from the address or hash, so there is no chain to pick, and a transfer needs only its
  hash.
- An answer names the list, the listed party and the programme. It has no date, because OFAC's file has none.
- OFAC's list decides. The on-chain list is a second source for EVM addresses: when it cannot be asked the answer
  still stands and says so.
- The list is kept current by the defi worker, which already reads the chains, and is loaded at once if a check
  finds none. A copy older than three days is not used: checks read "could not screen" until it loads again.
- There is no "pending" state: the sanctions lists answer in the same call. Phase 3 adds it if the provider needs
  it.
- The alert measure exists on a fund only, not on a sleeve or manager. Its critical rule is created the first time
  a fund has a check to review.
- Running a check and reviewing one are for Admins; everyone signed in can read the tab.
- A flag is kept when a later check of the same wallet fails: it never turns into "could not screen" by itself.
  It is lifted only by an answer every source took part in.

**Changed after the code reviews of the pull request** (Copilot, 8 and 9 December 2026; each point has a test):

- A flag that only the on-chain list gave is no longer lost when that list cannot be asked on a later check.
- A contract call on an EVM chain is no longer read as complete (see the limits below).
- The list is refused when OFAC's second file comes back empty or as something else, where before it would have
  loaded with about half the addresses.
- Re-screening after a listing no longer depends on the process that loaded the list: what is still to do is kept
  in the database and tried every half hour. Each check has its own three days from when it was found; after that
  it is left as "could not screen". A transfer that could not be read completely, the first time or again, keeps
  the addresses that were read, so a later listing of one of them still finds it.
- A flagged transfer that someone has decided about is opened again when another of its addresses is listed. A
  decision is kept when a later check finds nothing new.
- A load of the list that another load overtook is dropped. It may be the older file, and saving it would take
  away what the newer one added.
- A Solana address that happens to start with "bc1" is no longer compared as a Bitcoin address.
- The Compliance tab starts afresh when the fund changes; a result from the previous fund no longer stays on it.
- A check that read the list just before a listing was loaded, and was saved just after the stored checks were
  matched, is found on the next round: a listing is matched every round until it is an hour old.
- A finding of a source that cannot be asked on a later check is kept beside what the other sources find, and is
  not treated as new when the source is back.
- An answer of the on-chain list that is neither a yes nor a no is an error and no longer reads as "no".
- Two people deciding one review at the same moment: one decision is recorded, the other person is told.
- A wallet has one automatic check and a fund one default rule, also when two processes act at the same moment.
- The page always carries every connected wallet, however many flagged checks wait.

**Added after the merge, at the owner's request (9 December 2026).** An Admin can remove the checks people ran by
hand on a fund, with their history and the alerts they raised, from "Remove checks" on the Compliance tab. It is
for clearing a rehearsal before a demo. The checks of connected wallets stay; a wallet that waits for review keeps
its alert; the fund's rules stay; the removal is written to the audit trail with who and how many. The audit
entries of the removed checks themselves are kept.

**Limits of the sanctions-list provider.**

- It finds an address that is itself listed. It does not trace: coins one step away from a listed address read
  "Not listed". The tab says so beside every result.
- Solana transfers are not read (Solana addresses are checked). Bitcoin, Tron and seven EVM chains are.
- A transaction that calls a contract, other than a plain token transfer, reads "could not screen" on the EVM
  chains and on Tron unless a listed address is found in what could be read. A swap or a batch payment is such a
  call: the contract can pass coins on to addresses that appear nowhere in what the public nodes return.
- Any transfer touching more than 60 addresses reads "could
  not screen" unless a listed address is found in what could be read.
- The free public nodes refuse some older transactions on BNB Chain, Base, Arbitrum and Optimism. A second node is
  asked; if neither answers the check reads "could not screen".
- The on-chain list does not exist on Base.

### Phase 1 — Screening slot, address check, Compliance tab (as planned)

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

### Phase 2 — Transfer check, review, alerts (as planned)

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
| 15 | Connections, the wallet just added | Point at the tag under its address: "Not listed" (after phase 3: "Low risk · Chainalysis sandbox") | Every wallet is screened the moment it is connected |
| 16 | Compliance tab → the check box | Paste `0x098B716B8Aaf21512996dC57EB0615e2383E2f96`. The answer arrives within seconds: sanctioned, listed by OFAC as Lazarus Group, programme DPRK3 | A question that takes an analyst a login and a form takes one box here |
| 17 | The same box | Paste the Bitcoin transaction `8425dc79625378ee7437b91771ad3aa237d6ccec566f8ad6c11121bee46660b7`: one of its addresses is listed. After phase 3: the exposure by category, direct and indirect | The same box takes a transaction, and names which party in it is listed |
| 18 | The flagged check → Review | Open the row, assign it, add a comment, escalate | A flag has an owner and a history |
| 19 | Alerts, then Audit trail | Show the critical alert it raised and that it closed on the decision, then the record of the review | The same inbox and the same record as everything else in the system |

**If they ask.**

- *Does it stop a transfer?* No. The system cannot move coins. It tells you before you accept or send.
- *Is this Chainalysis?* Before phase 3: "these are public sanctions lists; Chainalysis plugs into this slot and we
  are waiting for sandbox access." After: "yes, their sandbox."
- *Is "not on these lists" the same as low risk?* No, and the screen says so. Tracing is the provider's work.
- *Which chains?* The ones the provider covers; each result names its chain.

**Before the meeting**, added to the guide's checklist: run both checks once and confirm they answer; keep the
address and the hash in a note ready to paste. Both were listed on 8 December 2026; a list can change, so they are
checked again on the day. Checks made while rehearsing stay on the tab until an Admin presses "Remove checks" there.

## 7. Not verified

- Chainalysis' API calls, sandbox behaviour, covered chains, limits and price: nothing of theirs could be read.
- Whether any provider's sandbox analyses real addresses or returns fixed answers.
- Elliptic's request fields were read from a shortened copy of its specification and need checking in full.
- TRM's terms for the public sanctions endpoint.
- Why the on-chain list is empty on Base.
- That treasury.gov, the public nodes, mempool.space and TronGrid answer Render's addresses as they answered the
  build environment's. The first check after the release shows it.
- Which lists besides OFAC's the fund must screen against (EU, UK, UN), and whether they publish addresses. This is
  a question for the fund's compliance officer or counsel, as is every threshold in this plan.

## 8. Decisions and steps for the owner

| # | What | My proposal |
|---|---|---|
| 1 | **Request sandbox access.** Ask Chainalysis for: an API key for a KYT sandbox and for address screening; whether the sandbox analyses real addresses or test values; the chains covered; request limits; whether results come at once or after a delay. The same to Elliptic | Both, after the demo (owner's decision); still the longest wait in the plan |
| 2 | Build phases 1 and 2 without waiting for the key | Done |
| 3 | Who may review a flagged check | Built for Admins; a separate Compliance role only if a reviewer should not also be able to change keys and limits |
| 4 | Whether a listed address may be saved as a wallet of the demo SMA, or only pasted into the check box | Check box only: nothing listed is stored against a manager, even an invented one. The system does not refuse it; a listed wallet would be saved and flagged |
| 5 | The indexing provider for EVM wallet history (phase 4) | Decide when phase 4 starts |
| 6 | Whether a risk profile of each held token is also wanted | Not in this plan; it is a different product from transaction screening and would be planned separately |
