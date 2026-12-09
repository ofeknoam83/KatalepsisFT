# Orbit demo guide

An eight-minute walk through Orbit, the RIA and SMA part of Katalepsis Fund Terminal: which screens to open, in
what order, what to say on each, and what to leave alone. It follows on from the fund demo in
`docs/demo-guide.pdf` and can also stand alone.

Written 9 December 2026. Figures in the screenshots move with the market: read them off your own screen.

## The one idea

> "An adviser runs every client's digital assets from one place: each client in their own account, on a model
> the firm approved, with their own rules and their own tax lots. Orbit keeps each account on target, shows
> what can be harvested for tax, and nothing trades until it has been approved."

Two comparisons the audience will have in mind, and where each is answered:

| They are thinking of | What it does | Where Orbit answers it |
|---|---|---|
| Eaglebrook | Crypto SMAs for advisers: model portfolios, coins in the client's own account, tax-loss harvesting | Steps 1, 2, 5, 6 |
| Franklin Templeton's Canvas | Direct indexing: an index rebuilt for each client under their own rules | Steps 3, 4 |

## Before the meeting

- Sign in with your own account, as an Admin or a Trader. One approval starts a proposal, and the person who
  generated it may give it; if asked, say so, and that the fund side requires a second person for real money.
- Open **Orbit → Overview**. Check the header says **Execution worker online**. If it does not, proposals
  will wait instead of filling: present steps 1 to 4 and 7 and say trading is paused.
- Decide which accounts you will use, and do not touch them before the meeting. Suggested:
  - **Hollis Charitable Foundation** (Harbor Lane Wealth, follows Digital Asset Top 10) for steps 4 and 5.
  - **Okafor Family Trust** (Harbor Lane Wealth, Core Balanced) for step 6.
- Rehearse on other accounts: **Mbeki Individual** (an index account) for customising and
  **Marchetti Joint Account** for harvesting. A rehearsal changes an account for good; that is why you
  rehearse elsewhere.
- To start over completely, an Admin uses **Overview → More → Remove example data**, then **Load example
  data**. Loading takes up to a minute or two and reads real prices; if they cannot be read it says so and
  loads nothing. Do it well before the meeting, not during it.

## Run of show

| # | Screen | The point to land | Time |
|---|---|---|---|
| 1 | Orbit → Overview | An adviser platform's whole book on one page | 1 min |
| 2 | Open a firm | Each RIA has its own clients, policy and fee | 1 min |
| 3 | Models → Digital Asset Top 10 | A library of approved models, each with its record | 1 min |
| 4 | A client account → Direct index → Customise | The index, rebuilt for this client | 2 min |
| 5 | The rebalance proposal | Checked, approved, filled, back on target | 1 min |
| 6 | Tax → Harvest losses | Losses turned into something useful, under the same control | 1 min |
| 7 | Client statement | What the client is sent | 1 min |

Short on time: 1, 4, 5 and 6.

### 1. The whole book

**Orbit → Overview**

Say: "Three advisory firms, eighteen client accounts. The top row is the business: assets, how many accounts
have drifted off their model, how many proposals are waiting for someone, and the losses that could be
harvested for tax today. Below it, what needs attention, in order."

Point at: the **Out of band** and **Pending proposals** tiles; the **Losses available to harvest** tile; the
drift ring on the right.

If they ask whether this is real: "The firms and clients are invented. Prices are real, the engine is real,
and trading is on paper."

### 2. One firm

**Click Harbor Lane Wealth**

Say: "Each firm has its own clients, its own approved list of models and its own restrictions. This one does
not allow derivatives and never buys DOGE. Its fee is 25 basis points: that is what the platform earns on
these assets, shown as a yearly figure and as built up this quarter."

Point at: the accounts table with each account's model and drift; **Investment policy** on the right.

### 3. A model

**Models → Digital Asset Top 10**

Say: "Twenty-six models, from a plain bitcoin and ether mix to indexes, trend rules, basis yield and covered
calls. This one is an index: the ten largest eligible assets by market cap, no stablecoins, no meme coins,
nothing above 25%. This is what it holds today, worked out now from live prices, and this is how it would
have done over two years."

Point at: **Target preview** (today's constituents and weights); the backtest figures.

Say plainly: "Backtests are hypothetical. Membership before today uses today's ranking, and the page says so."

### 4. The index, rebuilt for one client

**Overview → Hollis Charitable Foundation → Direct index → Customise**

Say: "This client follows that index, in their own account, holding the coins themselves. Their board does
not want privacy coins, and does not want more than a fifth in bitcoin."

Do: click **Privacy coins**. Under **Largest weight** click **Add a limit**, choose **BTC** and type **20**.
Let the table settle.

Say: "The index is rebuilt for them as I type. The excluded asset leaves, the next one in rank comes in, and
the rest is reweighted. Their account now differs from the published index by this much, and we expect it to
track it within this much a year. That is direct indexing."

Point at: **Active share** and **Tracking error**; the **Excluded**, **Max 20%** and **Added** tags.

Do: **Save rules**. The card now says the holdings are outside the band. Click **Generate a rebalance
proposal**.

Note: the published index is rebuilt once a month; a change of a client's rules rebuilds that client's index
at once.

### 5. Checked, approved, filled

**The proposal opens by itself**

Say: "Nothing has traded. This is a proposal: every order, the weight before and after, what it should cost,
and the checks it passed: restricted assets, order size, daily limit, cash. One approval starts it."

Do: **Approve**, confirm. Wait about ten seconds.

Say: "It fills on paper at live prices. The account is valued again the moment it finishes." Open the account:
"On target, on its own index."

If they ask about real trading: "Orbit trades on paper today. The Fund Terminal's execution engine sends real
orders to ten venues; moving Orbit's orders onto it is the next step."

### 6. Tax lots and harvesting

**Okafor Family Trust → Tax**

Say: "Because the client owns the coins, every purchase is a tax lot. After this year's fall most lots are
under water. Orbit shows the losses that could be realised and what that would save at this client's rates."

Do: expand one asset to show its lots. Click **Harvest losses**, confirm.

Say: "A harvest is a proposal like any other. It sells the lots at a loss and buys the same assets back at
once, so the client stays on their model and keeps the loss. Same checks, same approval."

Do: **Approve**. When it completes, point at **Realised loss** on the Harvest card.

Note: one order cannot be larger than the account's cap, so a very large position is harvested in more than
one go; the card shows what this proposal realises.

Say plainly: "These are planning figures, not tax advice. Buying back at once relies on the wash-sale rule not
covering directly held digital assets; if that changes, the buy-back waits, and that is one setting."

Note: a retirement account (any IRA in the list) shows "not taxable" and cannot be harvested. That is
deliberate and worth a sentence if someone opens one.

### 7. What the client gets

**On the account page, Client statement**

Say: "And this is what the client is sent: what the account is worth, how it has done against bitcoin, what it
holds against its target, what was traded, and the tax position. It prints to a PDF."

Close the tab. Finish on the Overview.

## Do not click during the demo

- **Halt** on an account, and the **kill switch** on the Execution page.
- **Delete** on a firm or an account.
- **Remove example data** under More.
- Anything on an account that follows a model with options (covered calls, collars, tail hedge): those
  example positions are shown as loaded and are not for generating proposals.

## Be accurate about what is not there

| Topic | What is true today | What to say |
|---|---|---|
| Real trading | Orbit fills on paper at live prices. No client account is connected to a venue | "On paper today; the execution engine behind the fund side is the route to real orders." |
| Custody | The custodian on an account is a label | "Custody connection per client account is next. The fund side already reads Coinbase Prime and wallets." |
| Clients | Three invented firms, eighteen invented accounts, real prices | "Example clients on real market prices." |
| Index history | Market caps of the past are not connected | "Backtests use today's constituents; a licensed history is on the list." |
| Tax | Lots, realised gains and harvesting for spot holdings. No tax forms, no household view | "Planning figures per account, not tax reporting." |
| Fees | The platform fee is a figure. Nothing is billed | "Fee accrual is shown; billing is not built." |
| Client access | Advisers and the platform sign in. Clients do not | "The client gets the statement." |

## Questions you are likely to get

- **Whose name are the assets in?** In a real account, the client's own account at the custodian; Orbit holds
  no assets. In this example the custodian is a label.
- **Can a firm restrict what its advisers use?** Yes: an approved list of models, restricted assets, a largest
  weight, and an order size above which the firm must say yes.
- **How is an index rebuilt for a client?** The client's exclusions go into the index rule itself; the next
  asset in rank takes the place and the weights are recalculated under the same cap.
- **Which lots does a sale use?** Highest cost first, so a sale realises the smallest gain or the largest loss
  it can.
- **Who can approve?** An Admin or a Trader. Model versions and anything that would go live need an Admin.
- **Is everything recorded?** Yes: every change is in the audit trail with who made it, and each proposal
  keeps its own timeline.
