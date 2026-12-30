# Changelog

## Unreleased

### Fixed: `AddKeyAsync` refuses the identity's own owner key (2026-12-30)

Adding a key that is already attached replaces it on the ledger, so adding the owner's own key, in any role, would have
left the identity with no owner and nothing able to re-key it. It is now a `Validation` error for every role, not only
when `Expire` is set, and nothing is sent.

### Fixed: a write that nobody answered no longer says it is safe to call again (2026-12-29)

`NodeUnreachable` had `IsRetryable` true for reads and writes alike. After a write, a node may have committed it and lost the reply,
and calling again signs a new transaction, so an app that trusted the flag could pay twice. The code is the same, but
`IsRetryable` is now false when a transaction, an order or a scanner invoice was sent and nobody answered. **If you retry on
`IsRetryable`, check your balance or the ledger before you send a write again.**

- Still true: reads, failures before anything was sent, `OnboardAsync`, `LeaveTenantAsync`, and `CreateInvoiceAsync` with a retry token
  (`FixedExpireAt`). Repeating those is safe.
- An error raised after the call claimed a wallet is never retryable, and `WalletId` names the wallet. Use it: the same call
  again claims another. This now covers `CreateScannerInvoiceAsync` with new wallets.
- `CreateScannerInvoiceAsync`: when the scanner does not answer, the error is `NodeUnreachable`. It was an `HttpRequestException`.
- `CreateInvoiceAsync` and `CreateScannerInvoiceAsync`: a cancellation after the claim is now a `VarnirException` with code `OutcomeUnknown`; the `OperationCanceledException` is its `InnerException`. So the error can name the wallet.
- `PostOrderAsync`: when none accepts and any gateway does not answer, the error is `NodeUnreachable`, `IsRetryable` false, because that
  gateway may have booked the order. It was `PlanLimit` or `TreasuryGated` if another gateway answered that. A 5xx with a JSON body no longer
  counts as an accepted order.
  - The message says that the order may be resting and to check your open orders first. The refusal of another gateway, `PlanLimit` or `TreasuryGated`, is its `InnerException`.
- `PlaceOrderAsync`: when one gateway asks for approval and another does not answer, the same signed order is raised for approval, as when all of
  them ask. If the proposal is refused, you get the `PostOrderAsync` error, because the order may still be resting.
- `FillOrderAsync`: when the ledger accepts the fill but returns no transaction id, the error is `OutcomeUnknown`. It was
  `ContractRejected`.

### Fixed: `MarketOrderAsync` could fill a second order after a lost reply (2026-12-29)

If a node took the fill and its reply was lost, the next node can refuse the same fill as already filled. `MarketOrderAsync`
read that as someone else's fill and filled the next order too, so the buyer could pay twice. It now stops with that
`LedgerRejectionException`, `AfterTransportFailure` set to `true`. **Check your balance or the ledger before you try again.** A clean "already
filled" still moves on to the next order.

### Fixed: answers that do not say a transaction failed are now an unknown outcome (2026-12-29)

`Transport.SendToAnyNodeAsync`, and every client method that sends through it, now gives a `LedgerRejectionException` with
`AfterTransportFailure` set to true for these answers. They looked like clean refusals, so an app could send a payment twice.

- `Result not confirmed, check <umid> before sending this transaction again`, which a coming Activeledger release adds as the
  last error. Every error is read now, not only the first.
- `Transaction Expired`: a node can answer it after an attempt that committed.
- `Transaction Exists` and `Could not check whether <umid> was already accepted`: the same bytes were accepted before, or the
  node could not tell.
- No commits and no errors, or a reply with no `$summary` (an HTTP 500 `{error}`).

`Umid` is the transaction to look up when the answer names one, and `LedgerErrors` is every error the node gave. When an
answer is undecided, the message is the undecided error, and the code follows it. The SDK never sends the transaction again
after such an answer. **Check the ledger before you do:** not finding the umid does not prove that nothing committed.

An answer with no commits and no errors was a plain `VarnirException`.

### Changed: `Activeledger.SDK` 2.7.0 (2026-12-26)

Up from 2.4.0. Canonical JSON is stricter: an integer that would not keep its value as a JavaScript number (past 2^53,
unless a double holds it exactly) is refused before signing. Send such a value as a string; every amount this SDK
takes already is one.

### Removed (breaking): a guardian's withdraw is no longer offered (2026-12-07)

`WithdrawRecoveryApprovalAsync` and the `SocialRecovery.WithdrawInput` builder are removed from the public surface (port of the chain-client change). Varnir.Recovery keeps its
`withdraw` entry unchanged; the SDK just does not offer it. The owner's cancel stays the way to stop a recovery.

### Changed (breaking): invoice creation never sends a tenancy member to a gateway (2026-12-06)

Breaking for a caller that matched on the code: on invoice CREATION, `TENANT_NEEDS_GATEWAY` becomes `Validation` (refused
before signing: a tenancy that does not allow member-signed invoices) or `ContractRejected` (the ledger's own refusal). A ledger
refusal that only says the identity "belongs to a tenancy" (a hub create the ledger counts as a member's) is a generic
`ContractRejected`: "The ledger counts this identity as a tenancy member, so it refused the invoice: try again."

Port of the chain-client change. Every invoice is created on the ledger and signed by the member alone; the tenancy
gateway's `/v1/prepare-invoice` and `/v1/submit-invoice` are gone, so no invoice error points at them any more.

- A member whose tenancy does not allow member-signed invoices (no `memberSigned`, `live` signing, or an older
  membership record that names no tenancy) is `Validation` before anything is signed, not `TENANT_NEEDS_GATEWAY`: "this
  tenancy does not allow member-signed invoices".
- The ledger's own refusal of a member's create for that reason ("this tenancy approves each invoice" or "needs a live tenancy key's signature") is `ContractRejected`, in the same words.
- `TENANT_NEEDS_GATEWAY` is unchanged for a `live` tenancy's transfers, withdrawals and invoice payments.

### Changed: social recovery with guardian identities (breaking)

Port of the chain-client guardian-key recovery client (chain-client's `src/recovery.ts`, live contract
Varnir.Recovery 1.0.178), pinned byte for byte by the shared vectors
`recovery-guardian.json` (`RecoveryGuardianVectorTests`).

- New: `AcknowledgeGuardianAsync`, `ApproveRecoveryAsync`, `WithdrawRecoveryApprovalAsync`, `GetRecoveryBondAsync`,
  `BondRecoveryAsync`, `ReleaseRecoveryBondAsync`, and the pure `SocialRecovery` class (input builders, `TxBody`,
  `EffectiveConfig`, `AcknowledgedGuardians`, `IsProtected`, `EpochOf`, `BondSplit`, `RecoveryRefusal`, constants).
- Changed: `SetupRecoveryAsync` / `UpdateRecoveryAsync` take guardian identity ids and a threshold;
  `StartRecoveryAsync` names the `payer` whose bond it takes and returns the start `Umid`. Every recovery transaction
  goes straight to the ledger nodes, and every recovery read needs 2 agreeing nodes (never a gateway); an unreadable or
  disagreeing read throws a retryable `NodeUnreachable` instead of returning null. New constructor flag
  `allowSingleNodeRecoveryReads` (dev ledgers only).
- Removed, with no compatibility shim: the emailed-code scheme - `SubmitRecoveryCodesAsync`,
  `ResendRecoveryCodeAsync`, `RecoveryGuardian(id, email)`, `RecoveryConfig.Enabled` and `GuardianCount`, the `ownerEmail`
  argument of `SetupRecoveryAsync`, and the
  gateway-routed recovery reads.

## 0.10.0 - 2026-12-04

Version 0.10.0 in `Varnir.Sdk.csproj` (and the node-read `User-Agent`, `Varnir.Sdk-dotnet/0.10.0`). A GitHub-only release: tag `sdk-dotnet-v0.10.0`; nothing is on nuget.org. It covers everything since 0.9.0. The tag-free tenancy fee switch (`tenantFeeFromIdentity`) is OFF on testnet on 2026-12-04, so the tag-free withdrawal (W2), the fee bounds that use it and M-B on invoice payments change what this SDK signs only once it is switched ON; with it OFF a member's payment ends as before (a self-added tag the ledger refuses as switched off is sent once more untagged; an M-B payment is refused before signing). None of it is proven live yet.

### Changed: member invoice payments from policy keys and over approval thresholds (M-B, 2026-12-04)

Port of the chain-client change, as the Python port did it. Not yet proven live; the tag-free switch is OFF on testnet.

- `PayInvoiceAsync`: a tenancy member's TAGGED payment from a key with a spending policy, or one that needs co-sign or
  treasury approval, is no longer refused before signing once tag-free tenancy fees are on (`ReadTagFreeFeesOnAsync`,
  read fresh just before signing; any failure reads OFF). The ledger enforces the policy and raises the approval with
  the payer's tenancy fee in escrow (`Proposal.TenantFee`). Switch OFF: refused exactly as before. An untagged payment
  of a tenancy invoice that needs approval is still refused. The owner key's direct payment never reads the switch.
- `PayInvoiceTenancy.ApprovalProblem(..., tagFreeOn = false)` (internal): new trailing parameter, as chain-client's
  `o.tagFreeOn`.
- New `VarnirClient.ReadTagFreeFeesOnAsync(fresh = false)` and `TagFreeSwitch` (`ReadFromNodesAsync`, `ClearCache`),
  ported from chain-client `tag-free-switch.ts`: ON only when more than half of the distinct configured ledger nodes
  serve `<CryptoTransfer id>:data` with `tenantFeeFromIdentity.enabled` exactly `true`; cached 2 minutes (a read no
  node answered, 30 s); never throws (only the caller's own cancellation).
- `TransferProposal.Invoice` (`ProposalInvoice`: `Id`, `Wallet`) and `TransferProposal.TenantFee` (`ProposalTenantFee`):
  what an invoice-payment proposal pays, and the tenancy fee a raise holds in escrow, as the ledger stored them.
- `ConfirmTransferAsync` confirms an invoice-payment proposal: `$o` is `approved`, `to`, `tenant` (the escrow shard,
  while held), `invoice`, `wallet` and, for a tenancy invoice, `invoiceTenant` (the creator's shard, from the agreed
  node read at the confirm). One that records no invoice or recipient is refused before signing (`Validation`).
- Reads the shared vectors `pay-invoice-mb.json` (`PayInvoiceMbVectorTests`); `pay-invoice-tenancy.json` is unchanged.

### Added: tag-free L1 withdrawal (W2) and `QuoteTenantFeeAsync` (2026-12-03)

- An L1 withdrawal (`SendAsync` with `Settlement.L1`, the `Auto` fallback and the recovered-owner fallback) now reads
  this identity's own stream first and, for a member of a live tenancy in `membership` signing (the same
  `IdentityTenancy` rule a transfer tags by), names its shard UNSIGNED in `$o.tenant` with the fee bound
  `$i.owner.tenant = {version[, parentVersion][, maxFee]}`: never an `id`, never `$r.tenant`; a sub adds
  `$r.parent`; `$expire` stays last). It is priced from `rates.withdrawal`, enters at the tenant
  family's node, the advisory balance check counts amount plus fee, and `SendResult.Tenant` carries the shard and
  quote. Anyone else sends the plain withdrawal as before.
- `maxTenantFee` now reaches the L1 path: it bounds a member's `withdrawal` fee (signed as `maxFee`; one below the
  quote or malformed is `Validation`, nothing signed) and is ignored for a non-member. The `withdrawal` and `transfer`
  fees differ.
- Refused only because tag-free fees are off: the plain withdrawal once more, to any node, remembered for 5 minutes
  (with a cap too: the capped withdrawal names no id either). Under that memory a plain withdrawal refused "name its
  shard" clears it and is rebuilt with the shard in the same call; when the fresh read finds no tenancy the refusal is
  thrown with no second send. Never a plain retry after a transport failure. A tenancy the builder cannot use sends
  the plain withdrawal; a tenancy that cannot be read is `TenantReadFailed` naming the withdrawal.
- New: `VarnirClient.QuoteTenantFeeAsync(amountRaw)` returns `TenantFeeQuote {TenantId, ShardId, Transfer,
  Withdrawal}` (each a `TenantFee {Fee, Base, Overlay}`) or null for a hub sender; reads only, so a read client may
  call it. New pure functions `TenantTag.QuoteMemberFee` and `TenantTag.BuildMemberWithdrawal(MemberWithdrawalInput)`.
- The regenerated `requests.json`/`results.json` carry the own-stream read (`POST /a/stream`) before the order-book
  read on the four L1 send methods; the explicit-speed test leaves that read out of its POST comparison.

### Added: tag-free tenancy fees, client side (2026-11-30)

- An on-ledger transfer with no named tenancy now reads this identity's own stream and, for a member of a live tenancy
  in `membership` signing (the ledger's `tenantOfIdentity` rule: `tm.m`, the hash, not revoked, not stopped, a sub's
  parent not stopped), names its one valid shard.
  Anyone else sends exactly as before. With the optional, highly recommended fee cap (`maxTenantFee`) the transfer is the
  tagged form with the cap as `maxFee` (and `$r.tenant` while the shard copies are not all current, M3); a cap below
  the quoted fee is refused before signing. With no cap it is the tag-free form (`{version[, parentVersion]}`, no id,
  no bound; the ledger refuses a fee above 3% of the amount). A self-added tag the ledger refuses only because tag-free fees are off
  (a shard named without an id, a co-sign raise, a spending-policy key, a shard out of credits) is sent once more
  untagged. New pure functions mirror the reference: `TenantTag.MembershipTenancyId`, `IdentityTenancy`, `IsSwitchOffTagRefusal`, `ProposalEscrowShard`, `FeeBoundShape`.
- R2: confirming a co-sign proposal whose tenancy fee is held in escrow (`tenantFee.state` "held") names that shard as
  `$o.tenant`; the proposal carries it (`TransferProposal.TenantFeeShard`).
- Vectors: `tenant-tag.json` gains `identityTenancy` (28), `switchOffRefusals` (8), `escrowShards` (7) and
  `feeShapes` (13).
- Review follow-ups: a switch-off refusal that arrives after a transport failure is never retried untagged (the first
  send may have committed); after a switch-off retry the client sends untagged for 5 minutes without reading the
  tenancy (in memory, per client, never persisted; a change in the membership record ends it; an untagged send under that memory refused "name its shard", the switch now on, clears it and is sent once more, tagged, in the same call, and when that fresh read finds no usable tenancy the refusal is thrown with no second send, in every port alike; a send with a fee cap skips the memory, since the capped form names the tenancy id and the ledger accepts it with the switch off); a tenancy whose fee
  config the builder cannot use is sent untagged (the ledger decides) instead of blocking the send. `requests.json` and
  `results.json` are regenerated with the own-stream node read (`POST /a/stream`), which every harness now answers.

### Changed: no membership lease (2026-11-30)

- A tenancy membership has no lease any more (testnet contracts 1.0.168). The client no longer reads `tm.expires`: a member is judged on the record's hash and the
  tenancy's `revokedBefore` only, for a tagged transfer, a member-signed invoice, and paying an invoice as a member.
  A record past `expires` is still a member (it used to be refused with `TENANT_MEMBERSHIP_EXPIRED` or paid untagged).
  `TENANT_MEMBERSHIP_EXPIRED` is kept but no longer raised. The shared `tenant-tag.json` and
  `pay-invoice-tenancy.json` vectors gained the lease-less cases. The client assumes the lease-less ledger contracts that testnet runs.

### Added: `PayInvoiceAsync` pays tenancy invoices and pays as a tenancy member

- `PayInvoiceAsync(invoiceId, fixedExpireAt, tenantId, asMember)` now pays a tenancy invoice (the creator's shard is worked out as the ledger proves it and named as `$o.invoiceTenant`, last) and pays as a tenancy member. A member always pays tagged (`$entry: payinvoice` built on the tagged transfer, `$i.owner.invoiceId` and `ref`, `$o.invoice`, `$o.wallet`, `$o.invoiceTenant`), automatically for a member of the invoice's own tenancy, otherwise only with `tenantId` (`Validation` without it); a record the tenancy revoked pays untagged, a suspended tenancy is `ContractRejected`. Refused before signing: a tenancy that signs every transfer itself (`TenantNeedsGateway`), a payment that names a tenancy and would need a co-signer's or the treasury's approval, a tagged payment from a key with a spending policy, a balance below the amount plus the member's fee, and (retryable `NodeUnreachable`) a creator's shard that cannot be worked out or a tenancy that cannot price the payment. `PayInvoiceMemberMode.Refuse` refuses a member before signing, for a surface that cannot name a tenancy. `VarnirInvoicePayment` gains `ServiceFee`, `PayerFee`, `InvoiceShardId` and `PayerShardId`; `Invoices.PayInvoiceTx` takes an optional `invoiceTenant`. `PayInvoiceAsync`'s new parameters sit before `ct`, as `TransferOnLedgerAsync`'s `tenantId` does: a call that passed the cancellation token positionally as the third argument must name it. Pinned by the new shared `pay-invoice-tenancy.json` vectors (copied into the test output by the test project); `pay-invoice.json` is unchanged. Not yet proven live.

### Added: `PayInvoiceAsync` pays an open hub invoice from the payer's balance

- `PayInvoiceAsync(invoiceId, fixedExpireAt)` signs `Varnir.CryptoTransfer` `payinvoice` (one ledger transaction, no L1 transfer) with this identity's key and returns `VarnirInvoicePayment` (`InvoiceId`, `Umid`, `Held`/`Hold`, `Proposal`). Everything signed is read from agreed ledger nodes (no gateway fallback) and refused before signing when it cannot be paid: `NotFound`, `AlreadySettled`, `Validation` (own invoice, a held payment reserving it, a tenancy invoice: pay that on L1), `InsufficientBalance`. A lost reply re-reads the invoice: paid by this identity is `AlreadySettled`, else `OutcomeUnknown`. New `Invoices.PayInvoiceTx`, pinned with the pure refusal checks by the shared `pay-invoice.json` vectors (copied into the test output by the test project). `SendAsync` never routes here. The ledger switch `payInvoice.enabled` is off, so the ledger refuses it today. Not yet proven live.

### Changed: open-invoice helpers keep a reserved entry

- `Invoices.OpenInvoicesOf` / `Invoices.NextFreeAmount` keep a wallet index entry that carries `reserved` (a held `payinvoice` payment) past its expiry, and an entry without a string `invoiceId` is not taken, as `Varnir.Invoices` `openIndexOf` and `@varnir/chain-client` do. A listed entry names its hold. Five new shared `nextFree` vectors pin the rule.

### Changed: the cancel of a held invoice payment names its wallet

- `CancelHeldTransferAsync` names the invoice's wallet as `$o.wallet` when the hold is a held ledger payment of an invoice (`Varnir.CryptoTransfer` `payinvoice`: the hold stream's `invoice.wallet`), which the contract requires so the invoice's reservation is cleared; any other hold's cancel is unchanged. New helper `WithdrawalHold.HeldInvoiceWallet`. Ported from `@varnir/chain-client`. Speed-up of such a hold is refused (next entry). Paying an invoice from a balance is not live (contract switch off). Not yet proven live.
- `SpeedUpTransferAsync` of a held ledger payment of an invoice (`Varnir.CryptoTransfer` `payinvoice`: the hold stream records `invoice`) is refused with `VALIDATION` before anything is signed or any code attempt is spent: its release needs the invoice's streams (`$o.wallet`, `$o.invoice`, and `$o.invoiceTenant` for a tenancy invoice), which this call does not name. Wait for the hold to end, or cancel it with `CancelHeldTransferAsync`. Any other hold's speed-up is unchanged. Not yet proven live.

### Added: ledger-invoice follow-ups (Not yet proven live)

- A clean "Transaction Exists" on an invoice create is never `ContractRejected`. With the retry token the SDK re-reads the wallet (the usual retry lookup), then reads the invoice the entry's umid names (`Invoices.EntryUmidCandidates`: sha256 of the `$tx` bytes, and of the whole entry as this client sent it): ours and open is returned and registered; ours and paid, cancelled or expired is `AlreadySettled` with the new `VarnirException.InvoiceId`; anything else is `OutcomeUnknown`. The same after a refusal that follows a transport failure. Without the token it is `OutcomeUnknown`. A retry whose first invoice was settled no longer makes a second invoice when its rebuilt create is identical (same token, wallet and amount; classical keys at any build, every key at Activeledger build 51103 or more); below 51103 with a post-quantum key, or when the retry picks another wallet or amount, a second invoice is possible (an identical create is a Transaction Exists). Not yet proven live.
- "Nothing was signed" only where true: an error raised after a signed create was refused (no usable wallet, an unreadable wallet, a claimed wallet not yet visible, a next amount too long) says "Every create this call signed was refused, so nothing was committed." Not yet proven live.
- Member-signed tenancy invoices: a member of a tenancy in membership signing whose current invoice fee rule has `memberSigned: true` gets a tenancy invoice (`$i.owner.tenant` with `Invoices.InvoiceTermsFor`, `$o.tenant` its shard, `$r.tenant`, sent to the tenancy's entry node; `VarnirInvoice.Tenant`); any other member stays `TenantNeedsGateway`. The tenancy is read before any wallet is claimed without a token, and only after the retry scan missed with one. A wallet carrying the member's own tenancy's deposit fee is usable. New `InvoiceFees`, `InvoiceFeeTerms`, `InvoiceTenancy`, `InvoiceTenantTag` and the optional `tenant` argument of `Invoices.CreateTx`. Not yet proven live.
- Deposit minimum on create: `Invoices.LedgerInvoiceMinimumProblem` (the published defaults of `@varnir/network-codes` deposit-minimum.ts: testnet natives by canonical code where the network registry says `testnet`, else mainnet natives by symbol; USDT, TETHER, USDC, VUSDC one whole unit at the token's decimals; any other token and non-EVM/Tron networks not gated) refuses an amount below it with `Validation` before a wallet is listed or claimed and before anything is signed (a named wallet id and the token registry are read first). Not yet proven live.
- Pinned by the new shared `invoices-followups.json` vectors (copied in at build time).

### Changed (breaking): invoices are created on the ledger

- `CreateInvoiceAsync(CreateInvoiceOptions)` now builds, signs and sends a `Varnir.Invoices` `create` locally (own owner key, the client's own `SubmitAsync` as `SendAsync` uses), then registers the display copy with the scanner (`POST /api/invoices` with `ledgerInvoiceId`). `CreateInvoiceOptions` is `{ Name, Amount, Chain | WalletId, Currency, NewWallet, KeyMethod, ExpiresAt | ExpiresIn, OnAmountTaken, Description, Reference, CallbackUrl, FixedExpireAt }`. It reuses a wallet the account already owns, declines an amount already open on the wallet and names the next free one (`VarnirException.NextFreeAmount`; `AmountTakenMode.NextFree` opts in to using it, with `VarnirInvoice.AmountAdjusted`), and returns a `VarnirInvoice` with `Id, Path, Url, Wallets, Address, Chain, Token, Amount, RawAmount, AmountAdjusted, WalletId, ExpiresAt, Umid, Registered, RegistrationError`. A tenancy member gets `TenantNeedsGateway`. No new error codes.
- `FixedExpireAt` is the retry token and the expiry (the full rules are on `CreateInvoiceAsync`): the lookup scans every candidate wallet's open entries for the account's own invoice with that expiry, a call with a token never claims a wallet, an unreadable wallet or invoice is `OutcomeUnknown`, a token in the past is lookup only (a miss is `OutcomeUnknown` until token + 25 minutes + 60 seconds, then `NotFound`), `ExpiresAt` or `NewWallet` with a token is `Validation`, and a token may be at most 30 minutes ahead.
- The next free amount named in an `INVOICE_AMOUNT_TAKEN` message is one node's word and is never followed or reported: on a clean clash the SDK re-reads the wallet (agreed read) and works the amount out with its own `Invoices.NextFreeAmount`; `NextFree` follows it only if it is above the current amount and at most 50 units above the asked one, and `NextFreeAmount` is that local value. It is set only where the SDK computed it, never by a `VarnirException` constructor, so an unknown-outcome, tenancy, owner-key or scanner error carries null. A next free amount of more than 30 digits is refused locally (`Validation`, no next amount) before anything is signed.
- The pay-to address and wallet of a created invoice come from the wallet's agreed ledger state, not the gateway's wallet listing: a candidate whose ledger state is not owned by this identity, names no address, shows another address than the listing, or is on another network is skipped (and one that cannot be read is not used, and never triggers a claim). A freshly claimed wallet is re-read with backoff (0.25, 0.5, 1, 2, 4 s) until the ledger shows it as this identity's, else a retryable `OutcomeUnknown` carrying `WalletId` (retry with it; never claim again).
- "Agreed read" is only as strong as `nodeReadQuorum` (default 1: one node's word) for the testnet's invoices contract; for any other `invoices` contract id the invoice reads use at least 2 agreeing nodes whatever the setting (`allowSingleNodeInvoiceReads: true` opts out, for a private dev/test ledger), and fewer configured `LedgerNodes` than that is `Validation` up front, as is an empty list. The invoice reads (wallet owner, address and network, the clash recompute, the retry lookup) never use the gateway fallback, whatever `nodeReadGatewayFallback` says. A read that failed is never taken for an absent, unusable or foreign stream: with a retry token it is `OutcomeUnknown`, without one a retryable `NodeUnreachable`, and nothing is signed or claimed; `NotFound` is only a quorum agreeing the stream is absent.
- New: `CancelInvoiceAsync(id, fixedExpireAt)` (`Varnir.Invoices` `cancel`; a refusal after a transport failure re-reads the invoice: cancelled by us is done, paid or expired is `AlreadySettled`, else `OutcomeUnknown`), `RegisterInvoiceAsync` (retried on the scanner's "not yet" answers; a non-JSON 200 is a `VarnirException`), `VarnirInvoiceCancel`, `AmountTakenMode`, `VarnirException.NextFreeAmount` and `VarnirException.WalletId`, the testnet `invoices` contract id in the default config, the `allowSingleNodeInvoiceReads` constructor option, and the pure helpers in `Invoices` (`CreateTx`, `CancelTx`, `IdOf`, `Token`, `IndexKey`, `NextFreeAmount`, `OpenInvoicesOf`, `ParseAmountTaken`; amounts are decimal strings and `BigInteger` inside: the shared vectors carry 2^128 - 1 and the amount after it). Pinned by the new shared `invoices.json` vectors (copied in from the shared vectors at build time like the others; the client's signed bytes are compared as exact strings).
- A token's address and decimals (signed into the invoice) are read from the token registry stream through the agreed invoice read, never from a gateway's copy; an unreadable registry is a retryable `NodeUnreachable` and nothing is signed. A token the registry marks `enabled: false` is refused, and an ambiguous symbol (several matches, even one without decimals) is an error.
- A retry's wallet scan treats a listed wallet that is absent OR unreadable as `OutcomeUnknown` (with quorum 1 "absent" can be one resyncing node) and signs nothing. A call without a token where every node fails on the submit is `OutcomeUnknown` (check `ListInvoicesAsync`, do not retry blindly), not a retryable `NodeUnreachable`. A past token with a short `ExpiresIn` still runs the lookup-only path.
- **Renamed:** the old scanner-only call is `CreateScannerInvoiceAsync` (both overloads: wallet ids, and `NewInvoiceWallets`), for a network whose scanner has not moved invoices onto the ledger. Its request vector is unchanged. Callers of the old `CreateInvoiceAsync(walletIds, ...)` or `CreateInvoiceAsync(NewInvoiceWallets, ...)` must rename the call or move to the ledger invoice.

### Added: the tenant deposit fee

- `TenantTag.QuoteDepositFee`, `TenantTag.DepositFeeCharged` and `TenantTag.ParseDepositFeeRule`: the tenant deposit fee on one credited amount (max(floor(amount x bps / 10000), min), plus the activation on a wallet's first credited deposit, never more than half the amount), what the ledger charges (the lower of the wallet's `depositFeeRule` snapshot and the tenant's current rule clamped to Varnir's ceiling; the snapshot only on a wallet of the rule's tenant, the activation derived from the wallet: its snapshot row has one and `depositFeeActivated` is unset; a hex token looked up in lower case; a malformed row is no row), and reading the snapshot off a wallet's state. Pinned by the shared `deposit-fee.json` vectors.

### Added: payout status "Awaiting refund" (2026-11-23)

- `PayoutStatusInput.RefundAt` and `PayoutStatus.AwaitingRefundLabel`: a payout the network refused at the gas estimate reads "Awaiting refund" until its refund time, then "Failed — refunded" with the same reason; one that went through after all reads "Confirmed". Shared `core.json` vectors.

### Removed

- Removed: `ConsolidateAsync()` (the gateway route was removed; consolidation runs inside the gateway). Its request vector is gone from `requests.json`.

### Fixed

- The tag-free switch-off memory (the 5 minutes a client sends untagged after a switch-off refusal) is one immutable
  object behind a `volatile` field, so a concurrent reader never sees its expiry and membership record half-written.
  No public API change.
- The client's memory of held transfers no longer grows without bound in a long-running process, as in the reference. `WaitForTransferAsync` drops an entry when it sees the hold released, and `SpeedUpTransferAsync` (on release) and `CancelHeldTransferAsync` drop the one they act on; entries older than a hold lasts (24 h) are evicted on the next insert; at most 1,000 are kept, oldest first. Forgetting a hold is a direct lookup, not a scan. A hold that `WaitForTransferAsync` sees cancelled elsewhere is still remembered (until it ages out), so a repeat `WaitForTransferAsync` still rejects at once. No public API change.
- `Transport.GatewayGetAsync` (every unchecked gateway read: `GetIdentityStreamAsync`, `GetBalancesAsync`, `ListTokensAsync`, `ListPendingApprovalsAsync`, `OrderNeedsApprovalForAsync`, the reserved-balance check, holds, receipts and the rest) moves on to the next gateway on a 5xx, as it already did on a transport failure. Before, the first gateway's 5xx body was read as the answer: the gateway's fast 503 `{error: "Store unavailable"}` (store outage) would have made those reads see empty state or "not found". Every gateway failing is `NodeUnreachable`. A 4xx is still read as the answer. `GatewayPostAsync` and `SendToAnyNodeAsync` never move on because of a status, so nothing is sent twice. Pinned by new 503 cases in `results.json` and `TransportTests`.

- `GetRecoveryConfigAsync` moves on to the next gateway on ANY non-2xx, as the reference and the record read do. It stopped at the first gateway's 403, 404 or 429 and answered `null`, so one gateway behind a proxy or WAF hid a configured recovery. Pinned by a new `results.json` case ("configured after a 404").

- `SubmitRecoveryCodesAsync`, `FinalizeRecoveryAsync` and `ExpireRecoveryAsync` no longer read an unreadable recovery record as a missing one. A missing record stays `NotFound`; a read that failed is `NodeUnreachable`, retryable, with the read error as `InnerException`. The record read now moves on to the next gateway on a non-2xx, as the reference does. A plain-text answer already counted as "not there" for these methods; only the internal read path changed. Nothing is signed or sent in either case. `GetRecoveryAsync` itself is unchanged: it still answers `null` for any failure. Pinned by nine new `results.json` cases.

## 0.9.0 - 2026-11-12

### Added: SDK parity wave 1 (the TypeScript reference, shared vectors)

- Order book: `GetOrderBookAsync` and every method that reads the book read
  `GET /book/orders` first and fall back to `/orders` when it is not a list.
  The advisory reserved guard now runs in `SendAsync` (L1), `TransferOnLedgerAsync`
  (amount plus tenant fee), `CreateOrderAsync` and `BuildSwapAsync` (best-effort;
  `strictReservedGuard` on the client makes a book failure throw
  `NodeUnreachable`). `GetBalancesAsync` reports `Chain`, `Reserved`, `Available`,
  `ReservedKnown` and `Held`, includes held-only partitions, and a missing symbol
  falls back to the token key.
- Order proposals: `PlaceOrderAsync`, `ProposeOrderAsync`, `GetOrderProposalAsync`,
  `ListPendingOrderApprovalsAsync`, `ApproveOrderAsync`, `VoidOrderProposalAsync`,
  `ReleaseOrderHoldAsync`; `PostOrderAsync` now reads a gateway's plan-limit and
  APPROVAL_REQUIRED refusals (`PlanLimit`, `TreasuryGated`).
- New-recipient withdrawal holds: `SendResult.Hold`, `GetTransferHoldAsync`,
  `SpeedUpTransferAsync`, `CancelHeldTransferAsync`, `GetWithdrawalHoldSettingAsync`,
  `SetWithdrawalHoldAsync`, `LearnKnownAddressesAsync`, the `WithdrawalHold` parsers,
  and `WaitForTransferAsync(umid, hold, ...)`. New error codes `WithdrawalHeld`,
  `HoldCodeInvalid`, `HoldSpeedupLocked`, `HoldOwnerKeyRequired`, `HoldNotActive`,
  classified from the ledger's wording.
- Wallet check: `CheckWalletAsync`, `QuoteWalletCheckAsync`, `ListWalletChecksAsync`,
  `GetWalletCheckAsync`, `ShareWalletCheckAsync`, `RevokeWalletCheckShareAsync`, with
  `WalletCheckException` (`CheckNotEnabled`, `InsufficientCredits`, `QuoteExpired`,
  `HoldRejected`, `PriceTooHigh`, `UploadRejected`, `RateLimited`, `ChargePending`,
  `CheckUnavailable`), strict answer parsing, the TronGrid reader with the signed
  proxy fallback, and the Varnir.Plans hold. The testnet config now carries the
  `recovery`, `plans` and `plansConfig` contract ids.
- Social recovery: `SetupRecoveryAsync`, `UpdateRecoveryAsync`, `RevertRecoveryUpdateAsync`,
  `DisableRecoveryAsync`, `CancelRecoveryAsync`, `GetRecoveryConfigAsync`,
  `VarnirClient.RecoveryIds`, `VarnirClient.StartRecoveryAsync`, `SubmitRecoveryCodesAsync`,
  `ResendRecoveryCodeAsync`, `FinalizeRecoveryAsync`, `ExpireRecoveryAsync`, `GetRecoveryAsync`.
- `LeaveTenantAsync`.
- Pure helpers: `SignedMessages` (Sign, Verify, Text, Problem), `AddressLookalike.Find`,
  `PayoutStatus.Of`, `PlanLimits.Parse` and `AdvancedOfferedOn`, `MarketsAccess.Message`,
  `TenantTag.MembershipMasterOf`, `OrderProposals.OrderNeedsApproval`.
- `SpendPolicy` gained `CoSignOver`, `Recipients` and `AssetsAllowlisted`, and a policy
  is written with `version: 1`, as the reference does.
- `WatchPendingApprovalsAsync` takes an optional `onError`; errors never end the watch
  and a stopped watcher reports nothing further.
- Tests: `results.json` (60 cases) and all 98 `requests.json` methods are driven, with a
  guard that fails an undriven recorded method or a stale allow-list entry; the `core.json`
  helper sections; and `ParityBehaviourTests` for what no vector sees.

- Error code `IdentityRecovered` (`IDENTITY_RECOVERED`; `VarnirException.NewIdentity` is the successor
  parsed from the rejection), classified before every other bucket as the reference does.
- `onWarning` on the client constructor: told when the advisory reserved guard could not read the open
  orders and proceeded without it (the reference's `console.warn`).

### Changed (existing behaviour)

- **Recompile required** (binary-incompatible signatures; source-compatible for named or positional
  callers): the `VarnirClient` constructor gained `strictReservedGuard` and `onWarning` parameters; the
  `VarnirException` constructor gained `holdId`, `holdUntil` and `planLimit`; `WatchPendingApprovalsAsync`
  gained `onError` (after `ct`); `IsRetryable` is virtual. Add the new parameters last; none was inserted
  before an existing one.
- `WatchPendingApprovalsAsync` now catches exceptions thrown by the caller's own `onPending` handler and
  routes them to `onError` (swallowed when null) instead of ending the watch.

- `ListTransactionsAsync` defaults to `limit = 25` (was 20), as the reference and the vector do.
- `WaitForTransferAsync` defaults are now 120000 ms / 2000 ms (were 30000 / 1000), and a
  receipt reporting `success: false` throws `ContractRejected` instead of being returned.
- `GetBalancesAsync` falls back to the token key (or ledger code) for `Symbol` instead of
  null, knows the legacy `USDT`/`TETHER` keys, and the new fields above.
- The identity meta read escapes its colon (`/console/stream/<id>%3Astream`).
- `SubmitSwapAsync` no longer refuses a swap carrying fewer than two signatures: the
  reference sends it and leaves the refusal to the ledger, and the `submitSwap` vector
  carries one signature.
- `PostOrderAsync` throws `PlanLimit` / `TreasuryGated` when every gateway refuses for that
  reason (it was `NodeUnreachable`); `VarnirException.IsRetryable` is now virtual.

### Changed

- Node reads default to ONE node: `nodeReadQuorum` / `NodeReads.DefaultQuorum`
  is now 1 (was 2). Nodes are asked one at a time in the configured order;
  the first request names every id, later ones only the ids still unanswered;
  a node's usable answer (a state, or "not held") is believed as sent. A node
  that fails, times out, answers non-2xx, is over the body or value cap, is not
  a JSON array, or (per id) reports a locked marker, a non-string `_rev` or an
  uncanonicalisable state is passed over; if none answers the read fails
  ("none of the N ledger nodes gave a usable answer (node 1: ...)") and a
  transfer ends in `TENANT_READ_FAILED`. `nodeReadQuorum` 2 or more is the
  unchanged strict mode. The accepted range is a whole number >= 1 (was >= 2);
  below that throws `ArgumentOutOfRangeException`. Shared vectors: 69 node-read
  cases (49 strict, 20 single-node asserting the exact ordered requests).

### Added

- Tenant-tagged transfers: `TransferOnLedgerAsync(..., tenantId: id)` builds a
  membership-mode tagged transfer and submits it to the ledger nodes itself,
  with no tenant gateway and one signature (the sender's). Mirrors the
  TypeScript SDK's `transferOnLedger({tenant: {id}})`. The result carries
  `SendResult.Tenant` (`ShardId`, `Quote` with `Fee`, `Total` and, for a
  sub-tenant, `Base` and `Overlay`). New public pieces: `TenantTag`
  (`BuildMembershipTransfer`, `ShardIndex`, `ShardStreamId`, `QuoteFee`,
  `QuoteSplit`, `ShardsSynced`, `TenantMemberHash`, `MembershipProblem`),
  `MembershipTransferInput`, `MembershipTransfer`, `TenantQuote`.
- Quorum reads straight from the ledger nodes: `NodeReads.ReadStreamsAsync`
  (`POST <node>/a/stream`, a normal `User-Agent` set because Cloudflare 403s
  default agents with error 1010, ids with a colon refused before sending).
  In strict mode (`nodeReadQuorum` 2 or more; the default is now 1, see
  Changed) a read is accepted only when that many nodes agree on `_rev`, the stream's last `umid` and the content, with a strictly
  largest group. New `VarnirClient` constructor options `nodeReadQuorum` and
  `nodeReadGatewayFallback` (default false: no gateway is asked on this path).
- Error codes `TenantNotMember`, `TenantMembershipExpired`,
  `TenantNeedsGateway` and `TenantReadFailed` (wire spellings
  `TENANT_NOT_MEMBER`, `TENANT_MEMBERSHIP_EXPIRED`, `TENANT_NEEDS_GATEWAY`,
  `TENANT_READ_FAILED`), client-side only.
- Entry-node routing: `EntryNode` (rendezvous order over node positions,
  identical to `entry-node.ts`) and `Transport.SendToStreamNodeAsync`, which
  retries a lock refusal ("Busy Locks"/"IBL01") with the same signed bytes up
  to four sends and reports "Transaction Exists" on a resend as an unknown
  outcome (`AfterTransportFailure`). A tagged transfer enters at the tenant
  family's node (the parent's for a sub-tenant).
- Tests for all of it, against the shared `tenant-tag.json` vectors (15
  builder cases byte for byte, 12 quorum cases) and the entry-node golden
  vectors.
- The balance pre-check on `amount + fee` and `leaveTenant` were not ported
  with this; both are now (see the parity wave 1 entries above).
- Bitcoin Signet (`btc-signet`), beside `btc-testnet4`: the Bitcoin address
  table knows it (the same format as testnet4: `tb1...`, P2PKH 0x6f, P2SH
  0xc4; mainnet and regtest addresses are refused on it), and it is on the
  testnet chain list, from the regenerated `networks.json` and vectors.
- A new wallet for each invoice: `CreateInvoiceAsync(NewInvoiceWallets
  newWallets, name, amount, ...)` claims one wallet per distinct chain and
  assigns them all in ONE AssignOwner transaction, then raises the invoice on
  exactly those wallets and returns them on `VarnirInvoice.Wallets`. The request body
  gains `"newWallets": true` as its last key; without `newWallets` it is
  byte-for-byte unchanged. It is a separate overload, so wallet ids and new
  wallets cannot be mixed; a `native` invoice with more than one chain is
  refused before any wallet is created. Mirrors the TypeScript SDK's
  `createInvoice({newWallets})`. While the API's wallet index catches up with
  the new wallets, a refusal matching "every wallet must belong to this
  identity" is retried (re-signed) every 1.5 s, up to 10 times; invoices on
  existing wallets are never retried.
- `CreateWalletAsync` and new invoice wallets share one claim-and-assign path:
  a ledger refusal matching "Key already assigned" (another caller took the
  same pool wallet) is retried with fresh claims for every wallet, up to three
  attempts in all; any other refusal is thrown at once.

### Changed

- `CreateWalletAsync()` sends `?identity=` on the pool claim, so the gateway
  can refuse an account already over its plan's wallet allowance. That refusal
  (`code: plan_limit`) now throws `VarnirException` (`PlanLimit`, a new code) with
  the gateway's message at the first gateway instead of trying the next one.
- `send()` now checks the destination for the requested network before the
  by-address lookup and before signing, and refuses with `VALIDATION` (nothing
  is looked up, signed or sent). Inputs now refused that were passed through
  before: a mixed-case EVM address with a bad EIP-55 checksum; an address with
  surrounding whitespace; an EVM address without `0x`; a Tron address in its
  42-hex `41...` form (only the `T...` base58check form is a destination);
  an upper-case 64-hex identity id (identity ids are lower-case); an identity
  id under `settlement` `l1` (it is a ledger target, not an L1 address); an
  address of the wrong family for the network (a Tron address on an EVM
  network, an EVM address on Tron or Bitcoin, a mainnet Bitcoin address on
  testnet4); and any network whose family has no destination rules (Solana
  today), which fails closed. A send with no destination is refused too where
  the type allows it. Core contract section 5.2.

### Changed (scanner API, no SDK code change)

- `createInvoice` with a native coin (`currency: "native"`), or a token that
  is not a USD stablecoin, now needs every wallet on ONE network: wallets on
  more than one network are refused with HTTP 400 ("An invoice in a native coin
  or a non-stablecoin token accepts wallets on that coin's network only.").
  Stablecoin invoices may still span networks. The scanner also accepts a
  `currencies` list (several USD stablecoins, each payable as the full amount),
  which this SDK does not send yet.

### Added

- Arbitrum Sepolia is a chain: `Networks.ArbSepolia` (`"arb-sepolia"`).
- Polygon Amoy is a chain: `Networks.PolygonAmoy` (`"polygon-amoy"`).
- Base Sepolia is a chain: `Networks.BaseSepolia` (`"base-sepolia"`, its own
  ledger code), from the regenerated `networks.json`.

## 0.1.0 - 2026-09-28

### Changed

- `Activeledger.SDK` 2.4.0 now comes from nuget.org. The local feed and
  `fetch-deps.sh` are gone. 2.5.0 (docs only upstream) is not on NuGet yet.

### Fixed

- **A co-sign proposal behind a lagging read.** `SendAsync` /
  `TransferOnLedgerAsync` decided "held or sent" by reading the streams the
  transaction created, and a not-found read meant "not a proposal". Under
  Activeledger v5's P2P commit the gateway can read a node that has not written
  the commit yet, so a held transfer was reported as sent. Every created stream
  is now re-read with backoff (six reads over ~7.75 s), pinned by the generated
  `readback.json` vectors. If one never appears, the call raises the new
  `OUTCOME_UNKNOWN` error code carrying the committed umid: the transaction
  committed and must not be resent. A cancelled `CancellationToken` during that
  read-back throws `OutcomeUnknownException` (the `OperationCanceledException`
  as `InnerException`), not a bare cancellation.

- **`ConfirmTransferAsync` on a held on-ledger transfer.** The confirm named no recipient, so
  the contract had nobody to credit and the confirm failed in commit (engine
  1301). It now names the proposal's stored recipient stream on `$o.to` as
  `{"$stream": id}`, exactly as `@varnir/chain-client` does. The contract
  checks it and restores the wallet and address from the proposal. Pinned by
  the `confirmTransfer.heldTransfer` request vector. `TransferProposal` gains `Entry` and `Recipient` (`ProposalRecipient`).
- A transfer proposal raised before the ledger stored a recipient is refused
  with `VALIDATION` ("proposal predates recipient storage; void and
  resubmit") before anything is sent.
- The confirm now sends the reference's shape: `$entry` `"sign"` with the
  stored terms restated on `$i.owner`. It used to send `$entry` `"confirm"`
  with only `$stream`, which the contract accepted but no vector pinned.
- Needs the matching Varnir.CryptoTransfer deploy.
