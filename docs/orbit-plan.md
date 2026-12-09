# Advisor workspace: RIA and SMA accounts in Katalepsis Fund Terminal

Plan only. Nothing here is built. Written 9 December 2026 for a demo on 10 December.

## What we are answering

Two comments from the call:

- Eaglebrook: a crypto SMA platform for RIAs. Advisers put clients into model portfolios, the coins sit in the
  client's own account at a custodian, and the platform rebalances and harvests tax losses. It has since added
  direct indexing on an S&P crypto top-10 index.
- Franklin Templeton's direct indexing for RIAs (Canvas): pick an index, apply each client's own rules
  (exclusions, caps, tax), run thousands of accounts.

The demo has to show that the Fund Terminal does this for digital assets: an RIA's whole book, a model library,
a client account that tracks an index under its own rules, tax-loss harvesting, and a rebalance that is checked,
approved and executed.

## What Katalepsis already has, and what it does not

Read at commit `9847e4f`.

| Piece | In Katalepsis `Horizen.Ria` | State |
|---|---|---|
| RIA firms with policy (approved models, restricted assets, fee) | yes | copy |
| Client accounts (Trust, IRA, Joint, Entity), custodian label, limits | yes | copy |
| Model library: 26 models (indexes, core allocations, rule-based, basis yield, covered calls, collars) | yes | copy |
| Model versions with approval | yes | copy |
| Target engine, drift, in band / at edge / out of band | yes | copy |
| Proposals: first investment, rebalance, liquidation; pre-trade checks; approval | yes | copy |
| Paper execution with slices and fills | yes | copy |
| Backtests against benchmarks | yes, none seeded | copy, then run on real prices |
| Offline demo data: 3 firms, 18 accounts, 78 weeks of history, proposals | yes | copy, rename |
| Per-client exclusions and maximum weights | yes, set once in the wizard | copy, make editable |
| Tax lots, realised gains, tax-loss harvesting | no | new |
| Direct-index view: client's index against the parent index | no | new |
| Client statement | no | new |
| Fee accrual or billing | fee is stored only | new, display only |
| Custody connection for client accounts | no (a label) | not in this plan |

The module was built isolated on purpose: its own tables and its own database context, and one folder
(`Integration/`) that touches the rest of Katalepsis. That is what makes a one-day move realistic.

## Approach

Copy the module whole into this repository as one new project, switch it to Postgres, give it this system's
sign-in and roles, and run it on paper only. Then add the three things Katalepsis does not have.

This reverses two lines of `docs/parity-plan.md` phase 4 ("the model library and backtests are not copied",
"one way to trade, not three"). For the demo the advisor workspace keeps its own paper executor. Moving its
orders onto this system's execution engine is the first job after the demo, not before it.

Rules, the same ones the module was built under:

1. New code lives in `src/KatalepsisFT.Advisor/`, `tests/KatalepsisFT.Advisor.Tests/`,
   `src/KatalepsisFT.Web/Advisor/` and `ClientApp/src/app/advisor/`.
2. Existing files get registration lines only: the solution, two project references, `Program.cs` of Web,
   Worker and Jobs, `app.routes.ts`, one group in the side menu, the Dockerfile if a path needs it.
3. Own tables, prefixed, with their own migration history. No existing table changes.
4. One setting, `ADVISOR_ENABLED`. Off: no menu entry, the API answers 404, nothing runs. Rolling back is
   turning it off.
5. Paper only. Testnet and live modes are not offered; the wallet step of the account wizard is hidden.

## Stages

Each stage ends with the thing running locally, seen in a browser and screenshotted. Stage 1 alone is a
complete demo.

### Stage 1 — The module, moved (must have)

- [ ] 1.1 New project `KatalepsisFT.Advisor`: Domain, Engine, Execution, Backtests, Demo copied unchanged, each
      file headed with its source path and commit
- [ ] 1.2 Postgres: Npgsql provider, `text` columns, one fresh initial migration, migrate step added to the
      deploy job
- [ ] 1.3 Request handlers: result types, current user and roles taken from this system (Admin, Trader, Viewer)
- [ ] 1.4 Market data: Binance public (the host this system already uses), Deribit public; market caps from
      CoinGecko's public list in place of the CoinMarketCap client, with a stored fallback
- [ ] 1.5 Controllers under `api/advisor`, cookie sign-in, audit entries written to this system's audit trail
- [ ] 1.6 Background work (paper executor, valuation, backtests) in the core worker
- [ ] 1.7 Copied tests run here (the module's own tests, about 12,000 lines)
- [ ] 1.8 Screens copied to `app/advisor/`, six outside imports replaced, mounted at `/advisor`, "Advisor"
      group in the side menu
- [ ] 1.9 Restyle to this system's look: Inter, its colours, its tables, tags and page heads
- [ ] 1.10 Demo data seeded by the deploy job; firm and client names checked against names already used here
- [ ] 1.11 Run through in the browser: home, firm, account, model, proposal approve, execution to filled

### Stage 2 — Direct indexing, per client (the Canvas answer)

- [ ] 2.1 "Customise" panel on an account that follows an index model: exclude assets, cap a weight; saved as
      a new restriction version, target recalculated at once
- [ ] 2.2 Client's index next to the parent index: weights side by side, number of holdings, active share
- [ ] 2.3 Backtests of the index models run on real prices at seed time, so each model opens with its chart
      and figures

### Stage 3 — Tax lots and tax-loss harvesting (the Eaglebrook answer)

- [ ] 3.1 Tax lots per account, written from every fill and seeded for the demo accounts; unrealised gain or
      loss per lot, short and long term
- [ ] 3.2 Tax tab on the account: lots, losses available, realised this year, estimated saving at the
      account's own tax rate
- [ ] 3.3 "Harvest" proposal kind: sells loss lots above a threshold and buys back, through the same checks
      and approval as a rebalance. Buy-back is a setting (at once, or after a waiting period)
- [ ] 3.4 Firm and home pages: losses available across the book

### Stage 4 — What the client gets

- [ ] 4.1 One-page client statement, printable: value, return against benchmark, holdings against target,
      activity, realised gains and losses, fee
- [ ] 4.2 Fee shown as accrued revenue per firm (basis points on assets). Display only; nothing is billed

### Stage 5 — Ready to present

- [ ] 5.1 Pull request, CI green, merge, deploy, same run-through on the live site
- [ ] 5.2 Demo guide pages for the advisor part: run of show, what to say, what not to click, what is not there

## Run of show the build is aimed at (about seven minutes)

1. Advisor home: three RIAs, assets, how many accounts are off target, losses available to harvest.
2. One RIA: its clients, its policy, its fee.
3. Model library, then "Digital Asset Top 10": what it holds today, how it has done against bitcoin.
4. One client on that index: exclude two assets, cap bitcoin. The target changes while they watch.
5. Tax tab: lots, losses available. Harvest.
6. The proposal: orders, weights before and after, checks, approve. It fills on paper; the account is back
   on target.
7. The client statement.

## What will be true and must be said plainly

- Accounts, clients and firms are invented. Prices in backtests and previews are real.
- Trading is on paper. No client account is connected to a custodian; the custodian is a label.
- Backtests are hypothetical performance. Index membership before today uses today's ranking where history is
  missing, and the screen says so.
- The wash-sale rule does not cover directly held digital assets today, and a bill to extend it (H.R. 10357)
  was reported out of committee in September 2026. That is why buy-back timing is a setting. To be re-checked
  before anyone says it aloud.
- No billing, no household grouping, no client sign-in.

## Risks

| Risk | Answer |
|---|---|
| A large change goes to the live site the night before | Additive, behind one setting, own tables. Deployed tonight, not tomorrow morning |
| Stage 3 is new logic, not copied | It is cut first. Anything not seen working in a browser by the freeze stays hidden |
| Market-cap source fails during the demo | Stored fallback; the demo data itself needs no network |
| Two meanings of "SMA" in one product | The fund-style SMA stays where it is; advisor accounts are called "client accounts" |

## Not verified yet

- That every copied file compiles here with only the changes listed (first hour of stage 1 settles it).
- CoinGecko's public list answered from the build machine today; its limits from Render are not known.
- Whether the copied tests need anything beyond the SQLite test package.
- The exact time of the demo, which sets the freeze.
