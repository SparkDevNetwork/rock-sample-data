# Performance

Where a load's time and disk space go, and what could make Full 7 install faster. Full 7 SHOULD install in 2 to 3 minutes and MUST install in under 5 ([design spec](design-spec.md)). The [strategy](strategy.md) promises a few minutes for the largest dataset (it said under a minute until 2026-10-28).

## How it is measured

The loader times every load step, and the parts of its largest steps, with the wall clock. It reports each timing through its normal progress reporting, so the loader CLI prints them and Rock's installer gets them too:

- **Steps.** Each step ends with a line such as `  (4,412 ms)`.
- **Parts of a step.** Every step that takes more than about 5 seconds in Full 7 times its pieces, such as `  (Bulk email: 54,512 ms)`. Bulk email reports how long its copies took (`Bulk email copies`), and Rock metrics splits Insights into setting the people as of each run, Rock's SQL, and rolling back.
- **Bulk copies and index rebuilds.** After the last step, one line for each bulk copy (table, rows, and time) and each index rebuild.
- **Commit and total.** The commit, then `Done in ... ms.`

Each report that carries a timing has a `Timing` object (see [Using the library](../loader/README.md#using-the-library)). The [verify tool](../verify/README.md#receipts-and-the-publishing-gate) saves every timing in each receipt's `load` section. It also samples the database's used data and log space once a second, and records the file growths SQL Server's default trace saw. So every verify run leaves a record, and a slower load shows up in its receipt.

Timing only reads the clock. It never changes what is loaded.

To time a load the way a church installs, use the loader CLI's `--no-checks`. Rock's installer block runs no Cast expectations and none of the checks that run Rock's procedures inside the load, and the CLI and verify run them all, which adds about 48 seconds to Full 7.

## The 18-month email window

Email history now covers the 18 months before install instead of 2 years: bulk email and one-to-one email (decision D-email-18-months-1). Texts, pushes, the Communication Flows, and the calendar of occasions they read keep 2 years. Jon chose this over the other ways to cut rows that the second speed pass listed. On Full 7, bulk email is about 1,400 sends to 930,000 recipients instead of about 1,900 to 1.2 million.

**Full 7 now installs in about 204 seconds, down from about 249, and needs 12,400 MB instead of 14,500.** Measured on 2026-12-01 with the loader CLI's `--no-checks` on Rock 21.0.2, every part with check images and sample logins, each load on a fresh copy of the trusted base, on a quiet machine. These are the card measurements (decision 356):

| Dataset | Three loads | Median | Data and log after the load |
|---|---|---:|---:|
| Core 1 | 28.5, 27.6, 29.4 s | 29 s | 1,032 and 328 MB |
| Core 3 | 34.1, 33.5, 33.8 s | 34 s | 1,160 and 456 MB |
| Full 7 | 203.5, 213.7, 201.8 s | 204 s | 5,768 and 6,600 MB |

Core 1 and Core 3 are a few seconds faster than their alpha.19 cards, mostly from the second speed pass. Their space cards stay at 1,400 and 1,700 MB.

### Where the time goes now

Medians of the three Full 7 loads above.

| Step | Median seconds | Share |
|---|---:|---:|
| **Communications** | **74.0** | **36%** |
| &nbsp;&nbsp;Bulk email (its copies 29.2, which planning waits on) | 30.6 | 15% |
| &nbsp;&nbsp;Rebuild indexes, once for the whole step | 25.1 | 12% |
| &nbsp;&nbsp;One-to-one | 5.8 | 3% |
| &nbsp;&nbsp;Flows | 5.4 | 3% |
| Rock metrics (Insights 9.3) | 20.2 | 10% |
| Family analytics (Rock's count procedures 12.9) | 17.1 | 8% |
| Data integrity (Rock's visit dates procedure 8.3) | 12.5 | 6% |
| Attendance | 8.0 | 4% |
| Serving | 7.7 | 4% |
| Registrations | 6.9 | 3% |
| Logins, Giving, People, Duplicates, Giving analytics | 4 to 6 each | |
| Every other step | under 4 each | |
| **Total** | **203.5** | |

### Standard and Express editions, measured

The second speed pass describes the two estimates. Both were measured on 2026-12-01, on the same quiet machine:

| | Before the second speed pass, with 2 years of email | Now |
|---|---:|---:|
| Several cores (the cards) | about 283 s | 204 s |
| Standard-like: index builds and rebuilds on one core | 289.6 s | 203.6 s |
| Express-like: every query and rebuild on one core | 454 s (2026-11-25, a busier machine) | 234.5 s |

Building indexes on one core costs Full 7 only a few seconds here, so Standard edition installs about as fast as Developer and Enterprise. With every query on one core too, Full 7 takes about 30 seconds longer, still well inside the 5 minute limit. The Standard-like and Express-like loads are one each.

## The second speed pass

Loader 0.1.0-alpha.20 makes Full 7 install faster without changing a row. Each change was measured inside real loads, and a fingerprint of every table, row counts and a checksum of each column, matched the loads before it (see [How the data was checked](#how-the-data-was-checked)).

1. **Insights with a working index.** Rock's 26 Insights queries keep their filter values in local variables, so SQL Server guesses that about a seventh of the people match, when nearly all do. It joins four of Person's indexes with hash tables sized for that guess, and they spill to tempdb, about 2 seconds a run and 25 seconds for the 12 runs. The load now adds one index on Person that covers what the queries read, inside a savepoint, and rolls back to the savepoint after the last run, which removes it (decision 407). The runs also go forward month by month under that one savepoint, each worked out from today's values, so only the people whose values change are written (decision 374). Every run's rows, in order, hash the same as before.
2. **Check images drawn in the background.** When Communications starts, the loader works out what each check shows, then draws the checks on a background thread with a quarter of the processors, which leaves the rest to SQL Server when both share a machine and still finishes minutes before it is needed. The Check images step waits for the drawing and writes the images in the same order with the same Ids. Today's step already held all the images in memory at once, about 284 MB for Full 7, before its one copy. Now it holds them for a few minutes, inside Rock's web process during an install.
3. **A working index for Rock's attendance count procedure.** Family Analytics' attendance procedure looks up each person's check-ins by alias, then reads each one's date and occurrence from the Attendance table itself. The load adds an index with both just before the procedure and drops it right after (decision 407), and the procedure writes the same values.
4. **One update for the duplicate decisions.** Each of the 43 decisions was its own update, and each scanned the PersonDuplicate table. Now one update joins them all.
5. **Bulk email copies in the background.** Bulk email plans its sends in code on one core, then copies each chunk. Now each chunk copies on a background thread, on the same connection and transaction, while the loading thread plans the next one. Every other call to the database waits for the copy first, so nothing reads the rows before they are written, and a failed copy fails the load before it commits. The copies run in the same order with the same rows. Planning now hides behind the copies, but the copies run a few seconds slower beside it, so bulk email saves only about 3 seconds.

**Full 7 then installed in about 249 seconds, down from about 283.** Measured on 2026-11-25 with the loader CLI and `--no-checks`, as Rock's installer block loads, on Rock 21.0.2: every part with check images, sample logins, the default seed, and a pinned anchor, each load on a fresh copy of the trusted base. The machine is a 16-core laptop with SQL Server Developer Edition, and other work ran on it, so the loads alternated, before and after, and each pair saw the same noise. These three pairs ran without the Attendance working index (change 3), which saved about 4 more seconds in a test of Rock's procedure alone.

| Pair | Before | After | Saved |
|---|---:|---:|---:|
| 1 | 284.8 s | 251.4 s | 33 s |
| 2 | 282.9 s | 249.1 s | 34 s |
| 3 | 275.6 s | 233.1 s | 42 s |
| **Median** | **282.9 s** | **249.1 s** | **34 s** |

Three more loads before the change, not paired, took 309, 274, and 288 seconds. The data and log files after a load came to 14,544 MB before and 14,480 MB after, so the disk an install needs stays at the card's 14,500 MB.

Where the 34 seconds came from, in the part timings: Insights about 21, check images about 10, the duplicate decisions about 4, and bulk email about 3, with a few seconds given back across the other steps.

### Where the time goes now

Medians of the three loads after the change.

| Step | Median seconds | Share |
|---|---:|---:|
| **Communications** | **98.3** | **39%** |
| &nbsp;&nbsp;Bulk email (its copies 40.5, which planning now waits on) | 41.9 | 17% |
| &nbsp;&nbsp;Rebuild indexes, once for the whole step | 35.3 | 14% |
| &nbsp;&nbsp;One-to-one | 7.8 | 3% |
| &nbsp;&nbsp;Flows | 5.5 | 2% |
| Rock metrics | 20.9 | 8% |
| &nbsp;&nbsp;Insights (Rock's SQL 4.5) | 9.7 | 4% |
| &nbsp;&nbsp;Church metrics | 4.8 | 2% |
| &nbsp;&nbsp;Rock's weekly metrics | 4.0 | 2% |
| Family analytics | 20.7 | 8% |
| &nbsp;&nbsp;Rock's count procedures | 16.4 | 7% |
| Data integrity | 15.0 | 6% |
| &nbsp;&nbsp;Rock's visit dates procedure | 10.2 | 4% |
| Attendance | 8.8 | 4% |
| Serving (about 5 of it rebuilds `Attendance`'s indexes) | 7.6 | 3% |
| Logins (about 6 of it rebuilds `History`'s indexes) | 7.5 | 3% |
| Registrations | 7.0 | 3% |
| Giving | 6.5 | 3% |
| People | 6.2 | 2% |
| Duplicates (Rock's duplicate finder 4.5) | 5.3 | 2% |
| Giving analytics, Steps, Person attributes, Staff homepage, Assessments | 3 to 5 each | |
| Every other step | under 3 each, 24 in all | |
| **Total** | **249.1** | |

All bulk copies together took about 76 seconds, and all index rebuilds about 64.

### Tried and dropped

- **Keeping some indexes on during large copies.** An index whose keys get only a few values from a copy, such as ForeignKey, a created-by alias, or a device type, takes the new rows at the end of a few ranges, so keeping it on looked cheap. In a load, the copies took about 50 seconds longer, the rebuilds saved only about 7, and the log grew by about 6.5 GB, because every row is logged into each index that stays on.
- **An order hint on bulk copies.** Telling SQL Server that rows with their own Ids arrive in Id order could spare it a sort. No copy got faster.
- **More working indexes for Rock's Family Analytics procedures.** The Attendance index, left in place, made Rock's visit dates procedure slower by about as much as it made the attendance procedure faster, so the load drops it before the visit dates run. An index on AttributeValue made the giving procedure about five times slower.
- **Running Rock's Insights SQL on a copy of Person.** About twice as fast, but it rewrites Rock's SQL text. The working index is faster and leaves Rock's SQL as Rock wrote it.
### Standard and Express editions

SQL Server Developer and Enterprise editions use several cores for index builds and rebuilds. Standard edition still runs queries on several cores, but builds and rebuilds indexes on one. Express also runs batch mode on one core. Two estimates, each from loads on a scratch copy of the trusted base:

- **Express-like worst case.** With `ALTER DATABASE SCOPED CONFIGURATION SET MAXDOP = 1` on the scratch database, so every query and rebuild uses one core, the load before the change took 454 seconds, over the 5 minute limit. The index rebuilds, Rock's Insights SQL, the record dates and NCOA queries in Data integrity, Rock's count procedures, and the check images' copy all slowed the most. One load, on a machine with other work. A load after the change was disturbed by that work and is not reported.
- **Standard-like.** A temporary build of the loader CLI adds `WITH ( MAXDOP = 1 )` to the loader's index builds and rebuilds, and the queries stay parallel. On 2026-11-25 the machine was too busy to measure it. It was measured on 2026-12-01, after the 18-month email window (see [Standard and Express editions, measured](#standard-and-express-editions-measured)).

### How the data was checked

A script read every table of a loaded database: the row count, and for each column a checksum tied to the row's Id and a sum that ignores row order. Two loads of the same package and anchor before the change differ only in random Guids, clock times, password salts, encrypted MICR lines, and Person or image attribute values that store those Guids. The loads after each change matched the loads before it in every other column, check image bytes included. A load before and a load after on Rock 20.0.10 matched the same way.

## The first speed pass

Loader 0.1.0-alpha.15 rebuilds each large table's indexes once instead of after every part that copies into it. Communications defers the rebuilds of `CommunicationRecipient`, `Interaction`, and `InteractionSession` for the whole step, and `History` stays deferred until Logins have written their rows. Deferrals now nest (`RockDatabase.DeferIndexRebuild`), so an email writer's own rebuild only ends its own deferral. A load also fails before it commits if any table's indexes are still off. The rows written are the same, and every foreign key is still checked on every copy.

**Full 7 then loaded in about 173 seconds, down from about 238 to 263.** Full 7 has grown since, with Rock's metric history, the Data Integrity stories, and more, so see [the second speed pass](#the-second-speed-pass) for today's numbers. Wall-clock time on the shared test machine swings by 30% or more when other sessions run their own loads. So the fair comparison is paired: three loads of the same package with the loader CLI before the fix (`main`) and three after, alternating, on fresh copies of the trusted base, with check images and no logins.

| Pair | Before | After |
|---|---:|---:|
| 1 | 250 s | 175 s |
| 2 | 423 s (another session loaded Full 7 at the same time) | 173 s |
| 3 | 263 s | 172 s |
| **Median** | **263 s** | **173 s** |

The fix saved 75 to 90 seconds in each fair pair, about a third of the load. Verify loads tell the same story: medians of 172 seconds (four loads, fix for the communication tables only) and 202 seconds (four loads with the `History` change too, while two other sessions ran Full 7 verifies).

| | Before | After |
|---|---:|---:|
| Index rebuilds, whole load (verify medians) | 133 s | 64 to 67 s |
| Rebuilds of the four communication tables | 14 | 4 |
| Peak used data and log (verify) | 19,940 MB | 12,854 MB |
| Data file and log file after the load | 9,160 and 11,336 MB | 5,704 and 7,624 MB |

The peak space fell by about 7 GB, because three of every four rebuild rounds are gone, and under FULL recovery each round logged every row of the indexes it rebuilt.

### Loading with the indexes on: tried, and slower

Instead of turning the communication tables' indexes off and rebuilding them once, the copies could go into the tables with their indexes on. Two alternating pairs of CLI loads compared the two:

| Pair | Rebuild once | Indexes on |
|---|---:|---:|
| 1 | 137 s | 195 s |
| 2 | 227 s | 430 s |

With the indexes on, bulk email alone took 117 and 294 seconds, and the log grew to 18,888 MB against 7,624. It is slower and much larger, so the loader keeps rebuilding once.

### Family analytics and peer network

Measured on 2026-11-19 with one CLI load of Full 7 at the default seed, on a machine busy with other loads, so the times are high. The CLI and verify also run each step's check against Rock's own procedures, which Rock's installer skips.

| Part | Seconds |
|---|---:|
| Family analytics: read, replay 158 weeks, and write eRA | 5.5 |
| Family analytics: Rock's giving and attendance count procedures, with fresh statistics | 26.9 |
| Family analytics: check with Rock's eRA procedure (CLI and verify only) | 3.4 |
| Peer network: follows, two monthly runs, and 165,718 rows | about 10 |
| Peer network: check with Rock's two procedures (CLI and verify only) | about 15 |

Rock's count procedures look up each person in turn, so they grow with the Crowd. Fresh statistics on the tables they read cut them about four times on Core 1, from 12.5 to 3 seconds (decision 326). The PeerNetwork table takes 76 MB with its indexes.

## Before the speed pass

The rest of this page describes the load before loader 0.1.0-alpha.15. It is how the speed pass found its target.

Four verify loads of Full 7 on 2026-10-28, on Rock 21.0.2 (`C:\Development\Rock-21`), with the default seed and every part. They ran on a developer laptop with SQL Server 2025 Developer Edition, where other sessions' verify runs sometimes ran at the same time. The totals were 235, 240, 243, and 213 seconds. The median is **238 seconds**, close to the 228 on Full 7's card.

### Each step

Median seconds of the four loads, and each step's share of the median total. The medians of the steps do not add up to the total exactly.

| Step | Median seconds | Share |
|---|---:|---:|
| **Communications** | **175.9** | **74.0%** |
| &nbsp;&nbsp;Bulk email | 75.7 | 31.8% |
| &nbsp;&nbsp;One-to-one | 42.6 | 17.9% |
| &nbsp;&nbsp;Push | 38.7 | 16.3% |
| &nbsp;&nbsp;Texts | 15.5 | 6.5% |
| &nbsp;&nbsp;Flows | 1.0 | 0.4% |
| &nbsp;&nbsp;Setup, lists, and list members | 2.4 | 1.0% |
| Check images | 9.6 | 4.0% |
| Serving (6.1 of it rebuilds Attendance's indexes) | 7.6 | 3.2% |
| People | 5.3 | 2.2% |
| Attendance | 4.8 | 2.0% |
| Giving | 4.4 | 1.9% |
| Giving analytics | 4.1 | 1.7% |
| Small groups | 2.4 | 1.0% |
| Cast expectations | 2.3 | 1.0% |
| Steps | 2.3 | 0.9% |
| Prayer | 2.2 | 0.9% |
| Giving alerts | 2.0 | 0.9% |
| Achievements | 1.6 | 0.7% |
| Configuration | 1.6 | 0.7% |
| Notes | 1.1 | 0.5% |
| Connection requests | 0.7 | 0.3% |
| Calendar | 0.6 | 0.3% |
| Photos | 0.3 | 0.1% |
| Commit | 0.1 | 0.0% |
| **Total** | **237.6** | |

Logins landed on `main` after these four loads, and they are timed as their own step. One verify load with them took 241 seconds, of which Logins took 6.8. Its peak space was 8,925 MB of data and 11,561 MB of log.

### By kind of work

| Work | Median seconds | Share |
|---|---:|---:|
| Rebuilding indexes after large bulk copies | 133.1 | 56% |
| Bulk copies (about 9.4 million rows) | 58.6 | 25% |
| Everything else: generating rows in code, and other SQL | about 46 | 19% |

So the load spends most of its time in SQL Server, not in the loader's own code.

### Peak space

The whole load is one transaction, so SQL Server cannot reuse any of the log until it commits.

| Megabytes | Used before the load | Peak used | File after the load |
|---|---:|---:|---:|
| Data | 361 | 8,680 | 9,160 |
| Log | 16 | 11,260 | 11,336 |
| **Together** | | **19,940** | **20,496** |

That is about 20 GB of disk at the peak, more than half of it log. The four loads agreed within 70 MB. The data and log files grew 306 times in steps of 64 MB, which took about 8.5 seconds in all. These databases use the FULL recovery model, and the server has instant file initialization off, so SQL Server writes zeros over each new 64 MB before the load can use it.

**The recovery model changes the log, not the time.** One more pair of loads, with the loader CLI and check images, went into two copies of the trusted base: one left on FULL recovery and one set to SIMPLE, where SQL Server logs bulk copies and index rebuilds minimally. The FULL load took 220 seconds, and its log grew to 11,336 MB. The SIMPLE load took 241 seconds, and its log grew to only 7,240 MB. The data file reached 9,160 MB in both. That is one load each on a shared machine, so the 21-second gap is within the noise. But SIMPLE recovery clearly does not make the load faster. It only makes the log about a third smaller. Most of the log is the rows themselves, which must be logged in one transaction either way.

### The biggest costs

1. **Rebuilding the communication tables' indexes again and again: 118 seconds (50%).** A bulk copy of 10,000 rows or more turns off the table's nonclustered indexes, and rebuilds them afterward (`RockDatabase.BulkInsert`). Bulk email defers that rebuild until its last chunk, which is right. But each later part copies more than 10,000 rows into the same tables, so each one turns the indexes off and rebuilds them again over the whole table. A rebuild costs about the same whether 15,000 or 1.3 million new rows went in, because it reads every row in the table. `CommunicationRecipient` and `History` are rebuilt 4 times, and `Interaction` and `InteractionSession` 3 times:

   | Part | Rows it adds to these tables | Index rebuild seconds |
   |---|---:|---:|
   | Bulk email | about 6.1 million | 31 |
   | Texts | about 170,000 | 13 |
   | One-to-one | about 460,000 | 35 |
   | Push | about 300,000 | 37 |

   That is why One-to-one and Push take about 40 seconds each, though each writes less than a tenth of bulk email's rows. Texts cost less only because they write no `Interaction` or `InteractionSession` rows.

2. **Bulk copies of communication rows: 42 seconds (17%).** Communications writes about 7 million rows: 1.9 million each in `Interaction` and `InteractionSession`, 1.6 million in `CommunicationRecipient`, and 1.6 million in `History`. Each copy checks every foreign key (`CheckConstraints`), and every row goes into the log. Two choices double the row count: every interaction (an open or a click) gets its own `InteractionSession`, and every sent email adds a "Sent" line to the person's `History`, as Rock's email transport does.

3. **The log: about 11 GB.** The whole load is one transaction, so every row it writes stays in the log until the commit. Under FULL recovery, the repeated index rebuilds are logged in full too. With SIMPLE recovery the log is about 7 GB, so about 4 GB is full logging and the rest is the rows themselves. A church whose disk has less than about 20 GB free, or whose log has a size limit, gets a failed install.

4. **Check images: 9.6 seconds (4%).** About 7.6 seconds of it is drawing 7,178 check images in code, already on every core. The bulk copy is under 2 seconds.

5. **File growth: about 8.5 seconds (4%).** 306 growths of 64 MB each, with instant file initialization off. This depends on the server, not the loader.

The rest, about 46 seconds, is spread across 17 steps, and none of them takes more than 6 seconds. Most of it is planning in code: generating the Crowd, attendance, gifts, and giving analytics, and planning each communication.

## What is left

Rough sizes: small is under a day, medium is a few days, large is a week or more. The savings are estimates from the part timings of the loads above, not measured.

Most of what is left is SQL Server copying and indexing the communication rows, and Rock's own procedures. Of the ways to cut rows, Jon chose the 18-month email window (decision D-email-18-months-1). The other three change the data too, and stay here in case Full 7 grows. Their savings were estimated before the 18-month window, so each is now a little smaller:

1. **Drop the "Sent" History lines (small).** Rock's email transport writes one for every successful send. Saves about 14 seconds and about 1 GB.
2. **One InteractionSession per person per day (medium).** Today every open and click gets its own session. Sharing one among a person's opens and clicks on the same day saves about 4 seconds.
3. **Six months of Insights history instead of 12 (small).** With the working index, Insights takes about 9 seconds, so this saves about 4.

Without changing the data:

4. **Plan in parallel (large).** Planning in code is spread over many steps, and each step plans from earlier steps' results with its own seeded streams. Overlapping more of it with the database, as bulk email now does, is a large change for a few seconds each.
5. **Rock's own procedures.** Family Analytics' count procedures take about 13 seconds, its visit dates procedure about 8, and the duplicate finder about 4. They are Rock's, and the load runs them as Rock does, so they change only with Rock.

The strategy once promised "under a minute". That would need the row cuts above and much more. Full 7 loaded in about 55 seconds before the communications slices, and communications writes about 7 million of its 9.4 million rows.

**Measured on a fast server.** These loads ran on SQL Server Developer Edition, which has every Enterprise feature. SQL Server rebuilds an index on several cores only in Enterprise and Developer editions. On Standard and Express, which many churches run, each rebuild uses one core. [Standard and Express editions](#standard-and-express-editions) estimates what that costs.

Things the loader should not change: a church's recovery model or file sizes. Pre-growing the files would save about 6 seconds of file growth here, but those are the church's server settings.
