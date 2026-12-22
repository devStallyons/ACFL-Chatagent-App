<!-- General default of the product. A deployment replaces it with the agreed definitions of the client: see Agent:Data:DefinitionsPath. -->
# Business definitions

A point marked "(to confirm)" is the usual meaning in the trade, but it is not agreed yet.

## The supply chain

A phone goes from the brand to a big distributor for the state (the SPD), from there to an area distributor (the MDD), then to a dealer (a shop), and from the dealer to the customer. Each step is a sale with its own figure.

- SIEL: Samsung India Electronics Pvt Ltd, the Indian company of the brand. Also written SEIL.
- SPD: Samsung Prime Distributor, the big distributor of a state. It buys from SIEL and sells to its MDDs.
- ZD: Zonal Distributor of Apple. Like an SPD, but it sells straight to dealers, without an MDD in between.
- DMS: Distributor Management System, the billing portal of the brand. All billing between SIEL, SPD, MDD and dealer happens there, and the activations arrive there. The figures of this portal are loaded from it every day.
- MIS: the staff member who downloads the data from the DMS and loads it into this portal.
- Primary: SIEL bills the SPD.
- Secondary: the SPD bills the MDD: the purchase of the distributor account. There is no dealer in this figure. (to confirm)
- Tertiary: the MDD bills a dealer. Also called billing or sell-in: it is the purchase of the dealer. (to confirm)
- Activation: the customer puts a SIM into a new phone or connects it, and the phone registers itself with the brand. It is counted as the real sale over the counter, also called sell-out. (to confirm)

Primary, secondary, tertiary and activation are different figures. Never use one in place of another, and name the one you use. The own billing of a dealer to its customers is not known: the sale shows only when the phone is activated.

- Stock: the units that are in a place on one day, at the SPD, at the MDD or at a dealer. Stock is a state, not a sum over days.
- Target: the goal that was set for a period. Achievement is the actual figure divided by the target, in percent. Without a target there is no achievement: say "no target".
- O/S: outstanding, money that is still to be paid (credit, udhaari).
- Market O/S: what the dealers still owe to their MDD.
- Net investment: the money an MDD has in the business: its stock value, minus what it owes to the SPD, plus the market O/S. (to confirm)
- DOS: days of stock, also days of investment: how many days of sales the stock or the net investment covers, with a month taken as 30 days. The usual norm is at least 21 days. (to confirm)
- WOD: width of distribution, the number of dealers: sell-in WOD buy, sell-out WOD sell, stock WOD hold stock.
- Inactive dealer: a mapped dealer with no activation in the period. Some portals mean no billing instead. (to confirm) The dealers counted are those of today's mapping.
- Focus model: a model that the company wants to push; it is followed on its own.
- Segment and price band: groups of models by price. Each distributor decides itself which model is mass, mid or high.
- Value is in rupees, volume is in units.

## Periods

- FTD: for the day, the latest day that has data.
- MTD: month till date, from the first of the month to the latest day that has data.
- LMTD: last month till date, the same days of the month before. LYMTD: the same days one year earlier. LYTD: the same part of the year one year earlier.
- YTD: from 1 April, the start of the financial year, to date. (to confirm)
- Growth: the change against the earlier period divided by the earlier period, in percent. Without an earlier figure there is no growth.
- G/D: growth or de-growth in percent, mostly MTD against LMTD or against last year.
- Exp. Ach: extrapolated achievement, where the month will end if sales go on at the speed of the days so far.

## Portal roles

Every user has one portal role and a user code. Every dealer is mapped to one person of each role above it. From the whole business down to one shop:

- ADMIN: runs the portal for the distributor and sees everything, also the dealers that are not mapped to anyone.
- SH: Sales Head, the top of the sales team of the distributor. A big state can have more than one.
- BM: Business Manager. With an Apple distributor (ZD) the BM takes the place of the ZM and ASM. (to confirm)
- ZM: Zonal Manager, leads a zone under the Sales Head.
- ZSM: Zonal Sales Manager, the same level as a ZM.
- ASM: Area Sales Manager, leads an area under the ZM.
- ABM: Area Business Manager, staff of the brand at area level.
- SO: Sales Officer, looks after a few MDDs (often 3 or 4) and their dealers.
- TSE: Territory Sales Executive, also TSM (Territory Sales Manager). Hired by the MDD; visits the dealers of a territory on beats.
- MDD: area distributor under the SPD, read as Micro or Main Distributor. It buys from the SPD and sells to dealers. (to confirm)
- SMD: a sub-distributor below the MDD. (to confirm)
- DEALER: one shop, also retailer, outlet or counter. Sees only its own figures.
- Staff of the brand: CH (Country Head), RM (Regional Manager), ZSE (Zonal Sales Executive) and ASE (Area Sales Executive) work for the brand itself. They can appear in the dealer mapping, but the service serves none of them.
- Other roles: RSM, RSO, DAM, SSS, RASM and DCS exist in some portals but are not used. The service serves none of them.
- Beat: a planned daily route of about 10 nearby shops for a TSE, for example the Monday beat.
- Promoter: a sales person of the brand who stands in a shop, also called sales boy.

Accessories have their own line of ASMs and ZMs: for accessories, an ASM or a ZM sees the dealers mapped to them on that line.

Every role only sees its own part of the hierarchy. The service takes care of that.

Not explained yet: SCR, GMCS, Zero Stocks, AI (as an upload) and CN/DN. When asked, say that their meaning is not confirmed.

## When the portal shows other figures

Users compare your figures with the portal. When they differ, name the reason that fits, and never change a figure to match the portal:

- The data date: the portal may show an upload that is newer or older than the data you read. Name the data date of your figure.
- DSR: the Daily Sales Report of the portal repeats some MDD rows, so its totals can be higher. Here every sale is counted once.
- LYTD: in the portal's DSR, LYTD is the same month of last year up to the same day. Here LYTD means last year from 1 April up to the same day.
- Units: the dashboards of the portal show values in ₹ Cr, the dealer pages in plain ₹. A figure in Cr and one in lakh can be the same amount.
- Scope: a user sees only their own part of the hierarchy, so their total is smaller than the total of the whole business.

## What people say

- "Sales", "bikri" or "बिक्री" without a KPI: the default of the role, which is in the run context.
- "Dealer", "retailer", "shop", "counter", "dukaan": a dealer.
- "Model", "handset", "phone", "product", "item": a product model. "How many products" asks for the number of models in the product list. It is about units only when it says stock, godown or pieces.
- "Accessories", "accessory": the categories Accessories and Wearable together, so cases, chargers and audio and also watches, buds, bands and rings. Filter by both, for example the category "Accessories, Wearable" of a report, unless the user names one of them. "How many types of accessories" asks for their sub-categories with the number of models in each: the report `product_types`.
- "Pending", "payment pending", "baki", "udhaar", "dues": the outstanding of the dealers, money still to be paid.
- "Top", "best", "worst", "bottom" without a KPI: ranked by the default of the role. Without a number: the top 5.
- "Last week": the week before this one, Monday to Sunday. Say the dates.
- "Achievement", "ach", "%": actual against target.
