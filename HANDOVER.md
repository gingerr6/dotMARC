# dotMARC – Handover

_Last updated: Thursday 17 December 2026 (London time)_

## 1. What it is
- **dotMARC** is a self-hosted .NET (Blazor/MudBlazor) app that analyses DMARC aggregate reports. Upstream: [homotechsual/dotMARC](https://github.com/homotechsual/dotMARC).
- James runs his own fork, **[gingerr6/dotMARC](https://github.com/gingerr6/dotMARC)**, which has changes that upstream doesn't.
- The live instance is **dotmarc.mspcyber.uk**.
- Domains under DMARC management include bcdr.co.uk and budgetwaste.co.uk (budgetwaste sends through SMTP.com), plus client domains.

## 2. How a change gets live
1. A pull request is opened against `main` on the fork.
2. CI runs (the Build and test jobs; Deploy is skipped on PRs).
3. The PR is squash-merged. **Standing rule: "Always merge on passes".** Every PR (fixes and features) is merged as soon as CI passes, without asking James (confirmed 15 Nov 2026).
4. On `main`, CI passes, then the **Publish** workflow builds the container image.
5. The server checks for a new image every **15 minutes** and redeploys itself.
6. **From merge to live usually takes about 30 minutes.**

## 3. Recent work (merged)
| PR | What it did | Merge commit |
|---|---|---|
| [#45](https://github.com/gingerr6/dotMARC/pull/45) | Sender classification work. Google's unverified-forwarding pool gets its own forwarder entry, Groups.io is recognised as a mailing list, and likely-spoof sources are flagged. Also adds the first version of AI source suggestions. | 0a78d99 |
| [#46](https://github.com/gingerr6/dotMARC/pull/46) | Adds a role permission for AI suggestions and stops cutting off the reason text (it's now capped at 1,000 characters and wraps). The prompt now explains other domains it mentions, such as the SPF bounce domain. | 5d61b3fa |
| [#47](https://github.com/gingerr6/dotMARC/pull/47) | Fixes the dashboard group filter being lost when you navigate back to it. The filter is now kept in the page address. | fb146a34 |
| [#48](https://github.com/gingerr6/dotMARC/pull/48) | Removes the personal AI switch from the Sources tab and removes the role permission. Suggest now shows for every signed-in user once a provider is set up. | 54493fb |
| [#49](https://github.com/gingerr6/dotMARC/pull/49) | Fixes the group filter regression from #47. Clearing the Group crashed the Blazor circuit (the dropdown was removed mid-click), and MudBlazor's clear left an invisible open list that swallowed the next click. The dropdowns now stay on screen while loading, `SearchableSelect` closes its list after a clear, and the address is updated with `history.replaceState` instead of a second navigation. | c605f5b |
| [#50](https://github.com/gingerr6/dotMARC/pull/50) | Adds **Suggest fix** on the Alerts page: asks the connected AI provider how to fix one open alert and shows a summary and steps under the row. | 50eb078 |
| Upstream merge | Merges upstream up to **v0.10.3** (53 commits): SuperOps PSA, mailbox access checks and Poll now on the dashboard, Entra/Graph consent explanations, RBAC for Applications docs, domain links on Alerts, the sponsor link setting, and package updates (MudBlazor 9.13, MailKit 5, EF Core 10.0.15). | (see PR) |

## 4. Open / in progress
- Nothing in progress. The group filter regression from #47 is fixed in #49.

## 5. How the main features work
### Sender classification
- Known senders are matched by hostname, with the longest matching suffix winning. Where there's no hostname, CIDR IP ranges are used instead.
- A source is flagged as a **likely spoof** when all of these are true:
  - it isn't a known sender;
  - SPF and DKIM both failed;
  - it sent 50 messages or fewer;
  - it has no reverse DNS name, or the name looks like a home or dynamic connection.
- A saved decision (**Approved**, **Forwarder** or **Not ours**) always overrides the automatic classification. **Forwarder** was added as a decision in December 2026; before that, forwarders were only recognised from the built-in list.
- **Detected forwarders** (`ForwardingDetector`) are unrecognised IPs whose mail still carries the domain's own DKIM. Counted when most of the source's mail is one of: the receiver said it was forwarded; the signature was broken in transit; the signature survived and the envelope is still the domain's; or the signature survived, the envelope was rewritten to someone else, and there is extra evidence it was a recipient's filter. That last case is SiteGround-style: BCDR mailed someone at acl-it.co.uk, the filter at `delivery.antispam.mailspamprotection.com` rewrote the envelope and either signed again as `antispam.mailspamprotection.com` (same organisation as the server's name) or is the envelope domain's own MX. A plain ESP with the domain's DKIM and its own bounce domain, and neither of those, is not called a forwarder. The MX check uses the existing DNS-over-HTTPS MX lookup, remembers answers, and only runs for the few records that already have aligned DKIM and a non-aligned envelope. The Sources tab, the automatic review and the unapproved-sender alert do it. Enforcement readiness uses the cached server name (so the re-signed case counts) and does not look up MX, because that page assesses every domain at once.
- **Suggest** is also told `ownDkimPassed` (the domain's own DKIM passed) and `dmarc` (pass when aligned SPF or aligned DKIM passed). A passing signature from the domain itself is never "likely spoof": it cannot be forged. With SPF failing, that mail is a forwarder or a service, and a third-party envelope whose filter relayed it points to forwarder. The automatic review's prompt says the same. A forwarder requires the domain's own DKIM signature to be present (passing, or broken on the way).
- **Own sender, not set up** (`MisconfiguredSenderDetector`): at least half the source's mail failed DMARC, there is no DKIM signature of the header-From domain at all (none, or only third-party signatures), and auth_results SPF passed for an envelope domain that is not aligned. That envelope has to be a known platform (`KnownSenders`, including WP Engine / `mail1.wpengine.com` and MailChannels), or it shares a registrable domain with the source's reverse-DNS name and that name is a known service. A random domain passing its own SPF is not enough, and a helo pass doesn't count. The real case is farmington.co.uk: 23.83.222.74, PTR `goldenrod.ash.relay.mailchannels.net`, SPF pass for `mail1.wpengine.com`, no DKIM. It used to be labelled spoofing noise, and Suggest called it a forwarder. The label **Own sender, not set up** wins over likely spoof and spoofing noise, stays in the unreviewed count, the review queue and enforcement readiness, and a saved decision still replaces it. It is not set aside the way noise and forwarders are.

### Automatic sender review
- Once a day after 03:00 UK time (and with **Run now** on Manage → **Sender review**, `/senders/review`), dotMARC goes through every monitored domain's Unreviewed senders.
- **Rules step:** a recognised service with at least 90% of its mail passing DKIM aligned with the domain is **Approved**. SPF alone isn't enough, because other customers of shared platforms (Microsoft 365, Google) pass the same include.
- **AI step:** what the rules leave goes to the AI provider set up for Suggest, with the same kind of aggregate facts. It asks at most **AI questions per run** (a setting, default 1,000), and doesn't ask about the same sender again for 7 days. Only a **high-confidence** answer decides anything: a legitimate service with at least 90% of its mail passing DMARC is **Approved**, and a forwarder is marked **Forwarder**. A **misconfigured_sender** verdict, and any answer about a source the detector already flagged as the domain's own sender that isn't set up, is left for a person: it is not approved and not marked as a forwarder. Everything else, including any spoof verdict, is left for a person with what the AI said. The demo never asks the AI. The facts include `misconfiguredSender` and `misconfiguredReason`.
- **Spoofing noise:** an unrecognised sender of 50 messages or fewer with nothing passing SPF or DKIM for the domain, whose reverse-DNS name is known and **not in the client's own organisation** (mail.contoso.com failing for contoso.com is left for a person), is set aside as "Spoofing noise" on the Sources tab, in the unreviewed counts and in the review, like a likely spoof. **Enforcement readiness** still counts it as needing review when it's at least 1% of the domain's mail, so a tiny domain isn't enforced past an unreviewed third of its mail. It is never a saved decision, and it comes back for review if any of its mail passes or it grows past 50. This was added after the first live practice run left 626 senders "for you".
- **"For you" list:** grouped by domain, with the domains that have the most senders passing DMARC first, and passing senders first within each.
- **Alert:** a live (not practice) run raises **Senders need review** (Info, no PSA ticket by default) for each domain with senders left for a person, and closes it for domains with none.
- It never marks anything **Not ours**, never approves mail failing DMARC, and never replaces an existing decision. Its decisions show as "Approved · auto" on the Sources tab, with the reason in the tooltip, and are audited as "Automatic sender review".
- Switched on, with **practice mode** off, under Manage → AI suggestions. Practice mode, on by default, records what it would do without saving anything. James asked for practice mode first, for about a week.
- Code: `src/DotMarc/Senders/SenderAutoReview.cs` (sender grouping and rules), `SenderReviewAi.cs` (the AI step's facts, prompt, reply and decision), `SenderAutoReviewer.cs` (the run), `SenderAutoReviewScheduler.cs` (daily), `Components/Pages/SenderReview.razor`.

### AI source suggestions
- An admin sets up an OpenAI-compatible provider at `/ai/settings` (under Manage, then AI suggestions). The API key is stored encrypted.
- For Claude, the endpoint is `https://api.anthropic.com/v1/` and the model is something like `claude-haiku-4-5` or `claude-sonnet-4-5`.
- Each request goes to `{endpoint}/chat/completions` with temperature 0.
- Only facts about the source are sent: IP, hostname, owner, country, volume, SPF, DKIM, disposition, current classification, auth results, and the domain being viewed, plus two fields derived from those (`ownDkimPassed` and `dmarc`). No email content is sent.
- The answer is one of five verdicts (legitimate service, forwarder, likely spoof, own sender not set up, unknown) plus a reason. Own sender not set up is the domain's own service that passed SPF for a platform envelope and has no DKIM signature of the domain. It is not saved as the decision.
- The verdict is **not saved** and **never** changes a source's decision. Every request is written to the audit log.
- Since #48, every signed-in app user can use it. **API keys and client portal users can't.**
- **Suggest fix on alerts (#50)** uses the same provider, key and access rules. It sends one alert (type, severity, title, message) plus the latest DNS check results for its domain, and shows a one-line summary and up to 8 steps under the row. Nothing is changed or saved; each request is audited as `alert.fix_suggestion_requested`. The demo hides it.
- The AI integration hasn't been tested end to end yet, because no Anthropic API key has been supplied.

## 6. Code map (fork)
- `src/DotMarc/Senders/` holds the classification and suggestion code: `SourceSuggestionService`, `SourceSuggestionSettingsService`, `OpenAiCompatibleSuggestionClient`, `SourceSuggestionFacts`, `UserPreferenceService` and the known-senders list.
- `src/DotMarc/Notifications/AlertFixSuggestion.cs` holds the alert fix suggestion (facts, prompt, reply parsing, service). `OpenAiCompatibleSuggestionClient` serves both kinds of suggestion.
- `src/DotMarc/Components/Pages/AiSuggestionSettings.razor` is the AI settings page at `/ai/settings`.
- `src/DotMarc/Components/Pages/DomainDetail.razor` is the domain page, including the Sources tab and the Suggest button.
- The dashboard's group filter is kept in the page address's query string (since #47). It is written with `history.replaceState` (`dotmarcReplaceAddress` in `App.razor`), not a Blazor navigation (since #49). `DashboardFilterSession` in `src/DotMarc/Reporting/DashboardFilter.cs` tracks which filter is shown and which load is current.
- Don't hide a MudBlazor input while its own event is still running (for example, replacing it with a spinner during a reload): its follow-up JS focus call throws and ends the circuit.

## 7. Working notes
- James usually dictates, so expect misheard words. "Deakin" means DKIM, and "Box Bush" is a client domain.
- Fix problems directly through PRs on the fork rather than handing James code.
- There is no bot login to the live instance, so changes are checked through CI and James's feedback.
- **Keeping up with upstream:** add `upstream` = `https://github.com/homotechsual/dotMARC.git`, then merge `upstream/main` into a branch off the fork's `main` (a merge, not a rebase: the fork's history is shared). Last synced at upstream v0.10.3 (`6ef1815`, 14 Nov 2026). Points that needed care last time:
  - The domain page chart: the fork keeps upstream's `DispositionTrend` but passes yesterday as the last day, and labels dates `d MMM` (UK).
  - Upstream's migrations can be dated before the fork's newest ones. EF still applies them going forward, but rolling back uses each migration's `.Designer.cs` model, and upstream's lack the fork's tables. Rebuild those Designer models from the fork's preceding migration plus the upstream change (done for `AddSponsorLinkVisibility` and `AddSuperOpsSettings`), then check with `dotnet ef migrations has-pending-model-changes`, `PsaDataMigrationTests`, and `dotnet ef database update 0` then back to latest on a scratch database.
  - Re-run a browser check of the dashboard group filter after any MudBlazor update: `SearchableSelect` works around MudBlazor's autocomplete clear behaviour.
  - Regenerate `website/data/openapi/dotmarc-api.json` (`DOTMARC_UPDATE_OPENAPI=1`) when the API or audit actions change, or the OpenAPI test fails.
