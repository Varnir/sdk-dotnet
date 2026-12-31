<picture>
  <source media="(prefers-color-scheme: dark)" srcset="assets/readme-header-dark.png">
  <img alt="Varnir" src="assets/readme-header-light.png">
</picture>

# `Varnir.Sdk` — the Varnir SDK for .NET

The C# sibling of [`@varnir/chain-client`][ts], [`varnir` for Python][py],
[the Kotlin/Java SDK][jvm], [the Go SDK][go], [the PHP SDK][php],
[the Rust SDK][rust], [the Dart SDK][dart] and [the Swift SDK][swift]. All nine implement [the SDK core contract][core], so an
amount, a network code, a transaction's bytes and an error code mean the same
thing in every language.

## Why it exists

A business that builds Varnir payments and settlement into its own product does
it through an SDK: send across chains (settling on the ledger when the
recipient is on Varnir, over the chain when not), raise invoices, and verify
webhook deliveries, with every transaction signed by a key that stays in the
caller's own process. That integration is how customers on the paid plans
(Hobbyist, Trader) use Varnir, and what it moves is metered in plan credits
([credits](https://docs.varnir.site/commercial/credits)). This
port exists so a C# backend can do it natively, held to the same bytes as
the TypeScript reference by the shared golden vectors.

## It does not reimplement cryptography

Canonical JSON, transaction submission and **all signing** — post-quantum and
classical secp256k1 — come from [Activeledger's own C# SDK][alcs], exactly as
`@varnir/chain-client` depends on `@activeledger/sdk-node`.

The classical half was ours at first: when this port was written,
`KeyPair.Generate(KeyType.Secp256k1)` threw `NotSupportedException`. Upstream
then shipped secp256k1 with RFC 6979 and low-S normalisation in 2.2.0, so
`Signing.cs` delegates instead, and our golden vectors are the gate that proved
the swap was safe. Deriving a public key from a private one is all that remains
there: upstream's `FromKeys` takes both halves and offers no derivation, and a
point multiply carries no nonce, no malleability and no encoding choice.

Signatures are over the **exact bytes** of a serialised transaction, so a
second implementation of byte-exact signing is a second thing that can
disagree — and a disagreement there is a payment the ledger rejects with `1220
Signature Incorrect`, a message that says nothing about serialisation.

## Install

`Varnir.Sdk` is not on nuget.org yet. Reference
the project from a checkout of this repository:

```xml
<ProjectReference Include="path/to/sdk-dotnet/src/Varnir.Sdk/Varnir.Sdk.csproj" />
```

`Activeledger.SDK` comes from nuget.org, so no extra package source is needed.

## Bitcoin addresses

Check a Bitcoin address before paying it. Networks are `btc`, `btc-testnet4` and `btc-regtest`; anything else, an address for the other network, a bad checksum or a witness version we do not pay is refused with `VALIDATION`. Bech32 comes back lower-case. Amounts need nothing new: Bitcoin is 8 decimal places, so `"0.0001"` is `"10000"` satoshis, and `send()` returns the ledger `umid` as on every chain (core contract section 5.1). `send()` itself refuses a destination that is not valid for the requested network (EVM with its EIP-55 checksum, Tron, Bitcoin) with `VALIDATION`, before the Varnir-known lookup and before anything is signed (section 5.2). The cases are generated from the TypeScript reference.

```csharp
Bitcoin.IsValid("btc-testnet4", "tb1qw508d6qejxtdg4y5r3zarvary0c5xw7kxpjzsx");  // true
Bitcoin.Normalise("btc-testnet4", "TB1QW508D6QEJXTDG4Y5R3ZARVARY0C5XW7KXPJZSX");  // lower-case
Networks.NetworkFamily("btc-testnet4");  // "bitcoin", even while the network is disabled
```

## Build and test

```bash
dotnet build src/Varnir.Sdk/Varnir.Sdk.csproj
dotnet test tests/Varnir.Sdk.Tests/Varnir.Sdk.Tests.csproj
```

.NET 8 SDK or later. The library targets `netstandard2.0` and `net8.0`, so
.NET Framework, Unity and Mono consumers work too. `TreatWarningsAsErrors` is
on, so a warning on either target fails the build.

> **Build status.** The net8.0 test suite builds and passes (run
> 2026-11-08). The netstandard2.0 target does NOT compile yet: `Bitcoin.cs`
> calls the `BigInteger.ToByteArray(isUnsigned:, isBigEndian:)` overload, which
> does not exist there. Fix that before releasing for .NET Framework or Unity.

The tests read the shared golden vectors, generated from the TypeScript
reference client, so this SDK is pinned to the same bytes, amounts and error
codes as every other Varnir SDK.

### The Activeledger dependency

`Activeledger.SDK` 2.7.0 comes from nuget.org. `nuget.config` names nuget.org
as the only source, with `<clear />` so a machine-level config cannot inject
another one.

## Use it

```csharp
using Varnir.Sdk;
using Activeledger;

var raw = Amounts.ToRaw("1.5", 6);              // "1500000"
var code = Networks.ToLedgerCode("niles");      // "TRX-NILE"
var identity = Keys.ComputeIdentity(publicKey); // no network call needed

var tx = Transactions.Send(
    identity, code, "#native", raw, "TSC9KBw...",
    contract: cryptoTransferContract, ns: "varnir");

// Serialise ONCE. These exact bytes are what gets signed and what gets sent -
// re-serialising is not guaranteed to reproduce them.
var message = Transactions.Canonical(tx);
var signature = Signing.SignPayload(message, privateKeyHex);
var envelope = Transactions.Envelope(tx, sigKey: identity, signature: signature);
```

A client that sends:

```csharp
// secp256k1: the identity is derived from the key. For a post-quantum key,
// use new VarnirClient(identity, privateKey: key) instead.
using var client = VarnirClient.ForPrivateKey(privateKeyHex); // testnet by default

var result = await client.SendAsync("niles", "1.5", "TSC9KBw...", speed: PayoutSpeed.Instant);
if (result.Held)
{
    // Over the key's co-sign threshold: a proposal, and NO money has moved.
}
```

## The repeat-payment guard: `ref` and `repeat`

`SendAsync` and `TransferOnLedgerAsync` both take an optional `ref` and
`repeat`. The contract refuses an identical payment (same sender, asset, raw
amount, recipient and `ref`) sent again within 10 minutes:

```csharp
try
{
    await client.SendAsync("niles", "1.5", other, @ref: "invoice-42");
}
catch (VarnirException err) when (err.Code == VarnirErrorCode.RepeatPayment)
{
    Console.WriteLine($"already sent as {err.PriorUmid} at {err.PriorAt}");
}
```

* `ref` distinguishes an otherwise-identical payment — two sends that differ
  only in `ref` are not a repeat. Any key may set it. Outside 1-256
  characters it throws `VarnirErrorCode.Validation` **before any request is
  made** — no network call, no signature.
* `repeat: true` deliberately resends an identical payment made in the last
  10 minutes. Only the stake-100 **owner** key may set it; any other key gets
  `VarnirErrorCode.NotOwner` (`"Repeat override needs the owner key"`).
* On the wire, `ref` then `repeat` are appended to `$i.owner` after every
  other field, and `repeat` is written only when `true` — a caller that sets
  neither signs exactly the same bytes as before.

## Committed but not confirmed: `OutcomeUnknownException`

`SendAsync` can throw after the transaction already committed: if the stream
it created can't be read back in time (read-after-write lag, more likely
under Activeledger v5's P2P commit), the SDK doesn't know whether it moved
money or is held for co-sign. **Never resend** on this error — confirm first:

```csharp
try
{
    await client.SendAsync("niles", "1.5", other, @ref: "invoice-42", ct: ct);
}
catch (OutcomeUnknownException err)
{
    Console.WriteLine($"commit unknown: {err.CommittedUmid}");
    // err.Message names the created stream to check with GetTransferProposalAsync,
    // or look err.CommittedUmid up in the transaction history.
}
```

A cancelled or expired `CancellationToken` during the read-back also ends in
`OutcomeUnknownException`, wrapping the `OperationCanceledException` as
`InnerException` rather than escaping bare — the transaction already
committed, and reading it as a timeout to retry would pay twice. See
[the error taxonomy](https://docs.varnir.site/sdk/core-contract#6-error-taxonomy).

## When to call again: `IsRetryable`

`IsRetryable` on an error means the same call may be made again without checking
anything. It is true on `NodeUnreachable` from a read, or before anything was
sent. It is false when a write was submitted and nobody answered: a node may
have committed it, and calling again signs a new transaction, which can pay
twice. Check your balance or the ledger first. Three writes stay `true`,
because repeating them is safe: `OnboardAsync`, `LeaveTenantAsync`, and
`CreateInvoiceAsync` with a retry token (`FixedExpireAt`). An error raised after the
call claimed a wallet is never retryable and names it in `WalletId`: use that
wallet, do not claim another.

## Payout speed on `SendAsync`

An L1 withdrawal takes an optional `speed: PayoutSpeed` — `Economy` (the
default), `Standard` or `Instant`; `PayoutSpeeds.All` lists them and
`PayoutSpeeds.ToWire`/`FromWire` convert to and from `"economy"` etc.

```csharp
var result = await client.SendAsync("niles", "1.5", "TSC9KBw...", speed: PayoutSpeed.Instant);
// result.Speed == PayoutSpeed.Instant; result.SpeedRecorded == true when the API stored it
```

* **Not built on the network yet**: every withdrawal still goes out
  immediately at the Standard rate. The choice is only recorded.
* Never signed into the `$tx` — the umid and the repeat-payment fingerprint
  are unchanged.
* An L1 result carries `Speed` (`Economy` when omitted). A held proposal and a
  ledger settlement carry neither `Speed` nor `SpeedRecorded`.
* Only an **explicit** speed is posted, after the withdrawal is accepted, to
  `POST /api/withdrawals/speed` with body `{"umid":"…","speed":"…"}`, signed by
  the identity's **own** key (never an attached `UseApiKey` key — the route
  accepts only the onboarding key). Best-effort: one retry after ~2 s on a 503
  or network error, 10 s per attempt, and it **never throws**.
  `SpeedRecorded == false` does not mean the send failed.
* An out-of-range value (`(PayoutSpeed)7`) throws `VarnirErrorCode.Validation`
  before any request is made.

## Invoices on the ledger

`CreateInvoiceAsync` makes the invoice on the ledger: the SDK signs a
`Varnir.Invoices` create with your own owner key and sends it to the ledger
nodes, then registers the display copy (name, description, reference, webhook
URL) with the scanner, which serves the pay page. The ledger holds the wallet,
network, token, amount and expiry, and decides which payment pays it. The
testnet config names the `invoices` contract
(`6957783681f591c5c85421bc778c483d9ffbdfb6cd4e8150adf3f61a0606a32e`); a network
without one is `Validation`, naming
`CreateScannerInvoiceAsync`.

An invoice is paid to one wallet in one asset. The SDK reuses a wallet you
already own on the chain, so one address carries invoice after invoice. If the
amount is already open on that wallet the call is declined and
`VarnirException.NextFreeAmount` names the next free one, worked out by the SDK
from an agreed read of the wallet (never taken from a node's message text).
`AmountTakenMode.NextFree` opts in to using it, at most 50 units above the
asked amount, and the payer then pays `invoice.Amount`, not the amount asked for
(`invoice.AmountAdjusted` says so).

```csharp
var invoice = await client.CreateInvoiceAsync(new CreateInvoiceOptions
{
    Name = "Order 1042",
    Chain = "niles",
    Amount = "25",
    Currency = "USDT",
    Reference = "order-1042",
    OnAmountTaken = AmountTakenMode.Refuse, // the default
});
Console.WriteLine($"{invoice.Url} {invoice.Address} {invoice.Amount}");

await client.CancelInvoiceAsync(invoice.Id); // frees the amount at once
```

A token may be named by its symbol or its contract address. On a Tron network the address may also be in Tron's base58 form (`T...`): it is decoded (base58check, version byte `0x41`) to the hex form the token registry uses, and a bad checksum is refused. On any other chain a `T...` address is refused with `Validation` before anything is signed.

Only your own owner key can create or cancel an invoice on the ledger (a scoped
`offledger` key with `invoices:create` cannot: `NotOwner`), and an identity that
belongs to a tenancy whose rules do not allow member-signed invoices is refused
before anything is signed (`Validation`; every invoice is member-signed, there is
no gateway path).

**Member-signed tenancy invoices** (Not yet proven live). A member of a tenancy
in membership signing whose current invoice fee rule has `memberSigned: true`
signs a tenancy invoice itself: the fee terms that apply now
(`Invoices.InvoiceTermsFor`), its shard as an unsigned `$o.tenant` and
`$r.tenant`, sent to the tenancy's entry node. `invoice.Tenant` carries the
tenancy id, the shard and the fees. The ledger checks the terms and the
membership again. A revoked membership is `TenantNotMember` (there is no
membership lease), an asset the tenancy does not invoice is
`Validation`, all before anything is signed. A wallet carrying the member's own
tenancy's deposit fee can take the invoice; one carrying another tenancy's
cannot.

**Deposit minimum** (Not yet proven live). A deposit below its asset's minimum
is never registered, so an invoice below it could never be paid:
`CreateInvoiceAsync` refuses it with `Validation` before a wallet is listed or claimed and before anything is signed (a named wallet id and the token registry are read first) ("The minimum payment on Tron Nile is 0.1 TRX. ..."). These
are the published defaults of `@varnir/network-codes`: testnet natives by
network (0.1 TRX on Nile, 0.00001 ETH on Sepolia, ...), USDT, Tether, USDC and
VUSDC one whole unit, any other token and Bitcoin not gated. A gateway's own
override is server config this client cannot see.

**After a lost reply, retry with the same token.** `FixedExpireAt` (ms, a few
minutes ahead, at most 30) is the retry token and IS the invoice's expiry
(`ExpiresAt` and `NewWallet` are refused with it); add random milliseconds so it
is unique per request. With a token, if `CreateInvoiceAsync` fails with
`NodeUnreachable` or `OutcomeUnknown`, the create may have committed: call again
with the same arguments and the same token. The SDK scans the open entries of your wallets for
your own invoice with that expiry and returns (and registers) it instead of
creating another; a call with a token never claims a wallet. A call without a
token cannot be retried this way: if every node fails on its submit (or one
refuses after another timed out) it is `OutcomeUnknown` ("may or may not have
landed"), never a retryable `NodeUnreachable`. Check `ListInvoicesAsync` and the
wallet's open invoices; do not call again blindly (in `NextFree` mode that makes
a second invoice at the next amount). A freshly claimed wallet the nodes have not
applied yet is `OutcomeUnknown` with `WalletId` and `IsRetryable` false: call again with
that `WalletId`, never claim again. A token already in the past only looks
(nothing is signed); a miss is `OutcomeUnknown` until 25 minutes and a minute
after the token, then `NotFound`. If the call claimed a wallet before failing,
`exception.WalletId` names it: pass it as `WalletId` on the retry.

A retry with the same token makes no second invoice when the rebuilt create is identical (same token, wallet and amount; classical keys at any build, every key at Activeledger build 51103 or more); below 51103 with a post-quantum key, or when the retry picks another wallet or amount, a second invoice is possible (Not yet proven live):
the ledger refuses that create as "Transaction Exists", and the SDK
reads the invoice that entry made. Still open, it is returned; paid, cancelled
or expired, it is `AlreadySettled` with `exception.InvoiceId` (a new order needs
a new token); anything else is `OutcomeUnknown`. Without a token a "Transaction
Exists" is `OutcomeUnknown`, never `ContractRejected`. An error raised after the
call signed a create that was refused says "Every create this call signed was
refused, so nothing was committed." instead of "Nothing was signed."

The reads that decide where a payer pays (the wallet's owner, address and
network, the token registry that gives a token's address and decimals, the clash recompute, the retry lookup) never use the gateway fallback.
Outside the testnet's invoices contract they use at least 2 agreeing ledger
nodes whatever `nodeReadQuorum` says, and a config with fewer nodes is
`Validation`; pass `allowSingleNodeInvoiceReads: true` only for a private
dev/test ledger. A read that fails is never taken for "not found": it is
`OutcomeUnknown` with a token and a retryable `NodeUnreachable` without one.
The pay-to address on the result is the wallet's agreed ledger state, not the
gateway's listing.

If the scanner refuses the display copy (a reference already in use, a bad
callback URL), the invoice exists and is payable: it comes back with
`Registered == false` and `RegistrationError`; fix it and call
`RegisterInvoiceAsync` (never create the invoice again).

`CreateScannerInvoiceAsync` is the old scanner-only call (`POST /api/invoices`,
no ledger transaction; this was `CreateInvoiceAsync` before), for a network whose
scanner has not moved invoices onto the ledger. It can still give an invoice
brand-new wallets of its own: one per chain, created and assigned to you before
the invoice is raised, so a payment into them can only match that invoice. A
`native` invoice takes one chain; two or more need a token such as USDT.

```csharp
var scannerInvoice = await client.CreateScannerInvoiceAsync(
    new NewInvoiceWallets(new[] { "sep", "niles" }), "Order 1042", "25.00", currency: "USDT");
// scannerInvoice.Wallets: the new wallets, one per chain - show the payer an address.
```

The pure builders and helpers are in `Invoices` (`CreateTx`, `CancelTx`, `IdOf`,
`IndexKey`, `NextFreeAmount`, `OpenInvoicesOf`, `InvoiceTermsFor`,
`EntryUmidCandidates`, `LedgerInvoiceMinimumProblem`), pinned by the shared
`invoices.json` and `invoices-followups.json` vectors: the bytes this client signs equal the reference's
serialisation, amounts included up to 2^128.

## Tenant-tagged transfers, and reading the ledger nodes directly

A member of a tenant (an identity that joined one in `membership` signing)
can pay with the tenant's fee tag **without the tenant's gateway**. Pass the
tenant's master stream id as `tenantId`:

```csharp
var sent = await client.TransferOnLedgerAsync("sep", "1.5", recipientIdentity, tenantId: tenantMasterId);
sent.Tenant!.Quote.Fee;     // charged ON TOP of the amount, in the same asset
sent.Tenant.Quote.Total;    // amount + fee: what the sender needs
sent.Tenant.ShardId;        // the shard stream written
```

The SDK reads the tenant master, a sub-tenant's parent and your own `tm`
record straight from the public ledger nodes (`POST <node>/a/stream`), builds
the tagged transfer exactly as the tenant gateway's `/v1/prepare` would, signs
it with your key alone (`$sigs` has one key, yours) and sends it to the
ledger nodes itself. It enters through the tenant family's entry node
(`EntryNode.Order`, rendezvous hashing over node positions, the same node the
tenant gateway and minigates choose) with the usual lock-refusal retry.

A node read comes from **one node** by default (`nodeReadQuorum: 1`): the
nodes are asked one at a time in the configured order, and the first usable
answer is believed as sent ("not found" included). A node that cannot be
reached, times out, answers non-2xx, sends an oversized or non-array body, or
reports the stream locked, is passed over and the next node is asked for the
ids still unanswered; if none answers, the read fails with
`TENANT_READ_FAILED`. `new VarnirClient(identity, nodeReadQuorum: 2)` (or 3, 4)
switches to strict mode: every node is asked at once and that many must agree
on the document's `_rev`, the stream's last `umid` and its content, with no
other group as large. Anything below 1 throws `ArgumentOutOfRangeException`
when the client is built.
`nodeReadGatewayFallback: true` lets a read that reached no answer be read
through the gateways' `/console/stream` instead; the default `false` asks no
gateway at all on this path. The reply is unsigned, so this is one node's word (or a majority in strict mode), not
a proof; the ledger recomputes the shard, the fee and the membership when it
runs the transfer.

Refused before anything is signed or sent:

| Code | When |
|---|---|
| `TenantReadFailed` | the master, a parent or your own stream could not be read with the required agreement (or agreed absent). Never a "not a member" verdict; retry |
| `TenantNeedsGateway` | the tenant is `live`: its key signs every transfer, so use its gateway |
| `TenantNotMember` | no usable `tm` for that tenant, or it was revoked |
| `TenantMembershipExpired` | no longer raised: there is no membership lease (2026-11-30) |
| `NotFound` / `ContractRejected` / `Validation` | not a tenant master (or a sub-tenant's parent is unusable) / suspended / bad ids, amount or fee config |

The wire spellings are `TENANT_READ_FAILED`, `TENANT_NEEDS_GATEWAY` and
`TENANT_NOT_MEMBER` (`ErrorCodes.ToWire`); `TENANT_MEMBERSHIP_EXPIRED` is no
longer raised (no membership lease since 2026-11-30). The
pure pieces are public too: `TenantTag.BuildMembershipTransfer`,
`TenantTag.QuoteFee`, `NodeReads.ReadStreamsAsync`. The cases are the shared
`tenant-tag.json` vectors.

`LeaveTenantAsync` ends a membership. The advisory reserved-balance check runs
before a send (see `strictReservedGuard`); the ledger is the final check.

## Verifying webhooks

`Webhooks` checks a delivery with only the webhook secret — no client:

```csharp
// rawBody: the request body bytes EXACTLY as received, before JSON parsing.
// HttpRequestMessage / HttpHeaders, or a Dictionary<string, string>:
if (!Webhooks.VerifyRequest(secret, rawBody, headers)) return Unauthorized();

// ASP.NET Core's Request.Headers is neither, so pass the two values:
var ok = Webhooks.VerifySignature(secret, rawBody,
    Request.Headers["X-Varnir-Timestamp"], Request.Headers["X-Varnir-Signature"]);
```

* `VerifyRequest` takes `HttpHeaders` or name/value pairs (a
  `Dictionary<string, string>`), matching `x-varnir-timestamp` /
  `x-varnir-signature` case-insensitively; a header sent twice counts as
  missing. `VerifySignature(secret, body, timestamp, signature)` takes the two
  values directly (the ASP.NET Core route: read them from `Request.Headers`).
* The body may be `byte[]` (hashed as-is, never decoded) or `string` (UTF-8).
* The signature is `v1=<hex HMAC-SHA256>` over `"{timestamp}." + body`, keyed
  with the secret's UTF-8 bytes; the timestamp is unix seconds and must be
  within `Webhooks.ToleranceSeconds` (300) either side of your clock
  (`toleranceSeconds` and `now` are overridable).
* Returns `false`, never throws. Constant-time comparison. HMAC is the
  platform's `HMACSHA256`.

## What is here

| | |
|---|---|
| Amounts | `ToRaw` / `FromRaw`, string arithmetic only |
| Networks | aliases, ledger codes, the registry key |
| Keys | key encoding, identity derivation, safe public-key comparison |
| Errors | the full stable code taxonomy, with classification, including `RepeatPayment` |
| Signing | classical secp256k1, byte-identical to the reference |
| Transactions | all five `$tx` shapes, byte-identical to the reference |
| Client | identity and stream reads, balances, tokens, send, transfer, onboard |
| Keys | add/remove, roles, scopes, spend policy, expiry, approval thresholds |
| Treasury | pending approvals, watch, confirm, void |
| Wallets | list, get, create, L1 balances |
| Commerce | invoices on the ledger (`CreateInvoiceAsync`, `CancelInvoiceAsync`, `PayInvoiceAsync`, `RegisterInvoiceAsync`; the builders in `Invoices`), the scanner-only `CreateScannerInvoiceAsync`, webhooks, deposits, receipts, transactions |
| Exchange | orders, partial fills, market orders, matching, co-signed swaps |
| Transport | gateway failover, and the commit-decides submission rule |

The surface follows `@varnir/chain-client`, the reference; the gaps are
below and in the CHANGELOG.

**Also here (SDK parity wave 1):**

| Area | What it covers |
|---|---|
| Order book | `GetOrderBookAsync` reads `GET /book/orders` first and falls back to `/orders`; the advisory reserved guard (`strictReservedGuard` to make it strict) runs in send, transfer, `CreateOrderAsync` and `BuildSwapAsync`; `GetBalancesAsync` reports `Chain`, `Reserved`, `Available`, `ReservedKnown`, `Held` |
| Order proposals | `PlaceOrderAsync`, `ProposeOrderAsync`, `GetOrderProposalAsync`, `ListPendingOrderApprovalsAsync`, `ApproveOrderAsync`, `VoidOrderProposalAsync`, `ReleaseOrderHoldAsync` |
| Withdrawal holds | `SendResult.Hold`, `GetTransferHoldAsync`, `SpeedUpTransferAsync`, `CancelHeldTransferAsync`, `GetWithdrawalHoldSettingAsync`, `SetWithdrawalHoldAsync`, `LearnKnownAddressesAsync`, `WaitForTransferAsync` (refuses a held transfer with `WithdrawalHeld`, throws on a failed receipt) |
| Wallet check | `CheckWalletAsync`, `QuoteWalletCheckAsync`, `ListWalletChecksAsync`, `GetWalletCheckAsync`, `ShareWalletCheckAsync`, `RevokeWalletCheckShareAsync`; owner-key signed, typed `WalletCheckException`s with `Retry` guidance |
| Social recovery (guardian identities) | owner: `SetupRecoveryAsync`, `UpdateRecoveryAsync`, `RevertRecoveryUpdateAsync`, `DisableRecoveryAsync`, `CancelRecoveryAsync`; guardian: `AcknowledgeGuardianAsync`, `ApproveRecoveryAsync`; payer: `GetRecoveryBondAsync`, `BondRecoveryAsync`, `ReleaseRecoveryBondAsync`; new key: `VarnirClient.StartRecoveryAsync` (names the payer, returns the session client), `FinalizeRecoveryAsync`, `ExpireRecoveryAsync`; reads: `GetRecoveryConfigAsync`, `GetRecoveryAsync` (2 agreeing ledger nodes, never a gateway; an unreadable read throws a retryable `NodeUnreachable`, never null); pure: `VarnirClient.RecoveryIds`, `SocialRecovery.EffectiveConfig` / `EpochOf` / `BondSplit` / `RecoveryRefusal` and the input builders |
| Tenants | `LeaveTenantAsync` (needs `tenants` in the config's contracts; the testnet config does not carry it) |
| Pure helpers | `SignedMessages`, `AddressLookalike.Find`, `PayoutStatus.Of`, `PlanLimits.Parse` / `AdvancedOfferedOn`, `MarketsAccess.Message`, `TenantTag.MembershipMasterOf`, `OrderProposals.OrderNeedsApproval`, `WithdrawalHold` parsers |

There are no known method gaps against the reference (the error taxonomy
includes `IdentityRecovered`, with `NewIdentity` set from the rejection). The new-recipient hold is
off by default on the network: it is a kill switch in `Varnir.CryptoTransfer`
([the new-recipient hold](https://docs.varnir.site/sdk/backends#payout-speed-and-the-new-recipient-hold)); a
send reports `Hold` only once it is on. Wallet-check scores are an internal
indicator, not a regulated rating or advice: show `WalletCheckResult.Disclaimer`
with them.

**Post-quantum identities work**, Falcon-512 and ML-DSA-65, including key
generation, and so do **recovery phrases** — all three key types, via
`Recovery.DeriveKeyPairFromPhrase`, or `Recovery.DerivePrivateKeyFromPhrase`
for the classical pair on its own. This SDK implements none of the derivation:
`KeyPair.FromPhrase` does the whole job, phrase validation included, so there
is no KDF here to drift from the others.

Upstream's derivation is **two constructions, not one**, and the distinction
saves an afternoon: post-quantum keys use `HKDF-SHA512` with the info string
`activeledger-seed-v1:<type>`, while secp256k1 uses the ordinary BIP-32 master
scalar, `HMAC-SHA512("Bitcoin seed", bip39Seed)[0..32]` — no HKDF, nothing
`activeledger-seed-v1` about it. secp phrases predate the post-quantum ones.
The classical path is gated on the key Activeledger's **Go** SDK derives.

**It does not recover a scanner identity created before the switch.** Varnir
used to carry two derivations of its own — `HKDF-SHA256` with info
`varnir/pq-keygen/v1:<type>`, and the BIP-44 child at `m/44'/1'/0'/0/0` — and
the same words give a different key under each. Nothing throws. Both are
deleted, with no legacy reader kept anywhere: a words-only backup issued before
the switch opens a different identity now, and anyone holding a private key is
unaffected.

### Where methods run

`ListTransactions` is served by any gateway and does **not** need the
centralized scanner: the gateway answers from the scanner's D1 activity feed
when it can reach it, and from its own rolling ~7-day cache otherwise.
Balances, transfers, deposits and the order book are gateway answers too.
Only the scanner's API origin is a hard dependency — invoices, webhooks and
`ListWallets` are signed `X-Varnir-*` calls to it, with no gateway
fallback. The full picture is
[docs.varnir.site/sdk/backends](https://docs.varnir.site/sdk/backends).

## Four things to get right

**There is no `double` or `decimal` overload on `Amounts`, deliberately.** A
`double` cannot hold 18 decimal places; at wei scale the rounding error is
whole tokens. An API that accepts one invites a caller to lose precision before
this code is reached.

**`$expire` is appended last, `$entry` is omitted entirely for onboard and
key-change, and an unsupplied optional field is absent rather than null.**
`{"to": null}` and an omitted `to` are different bytes, so a peer emitting one
disagrees with a peer emitting the other about what the same payment is.

**`$sigs` is keyed by the stream id being signed for**, never by the `$i`
object key — keying it `"owner"` fails with "Input Signature Incorrect".
Onboard is the one exception, using the literal `"otk"` because no identity
exists yet to key by.

**`ErrorCodes.ToWire` is a hand-written table, not a derived name.** C# spells
enum members in PascalCase; every other SDK spells these codes `UPPER_SNAKE`,
and that string is what crosses a process boundary. Deriving it would let a C#
rename silently change a value other languages match on.

## Why BouncyCastle is still referenced

Only for deriving a public key from a private one. Signing and verification are
upstream's now, and upstream uses BouncyCastle internally for the same reasons
this port did before the swap: .NET's own `ECDsa` returns a raw `r || s` pair
rather than DER, guarantees no RFC 6979 deterministic `k`, and will not
normalise `s`. All three would have to be built on top of it, and the third
fails quietly.

BouncyCastle arrives transitively with the Activeledger SDK, so it costs no new
dependency — but it is referenced explicitly rather than relied on as a
transitive gift, because a derivation that silently broke on an upstream
dependency change would break as a wrong-key failure.

## Related docs

- [SDK core contract][core]: the language-agnostic spec every port implements
- [.NET guide](https://docs.varnir.site/sdk/dotnet): the public guide for this SDK
- [SDK overview and backends](https://docs.varnir.site/sdk/backends)
- [`CHANGELOG.md`](CHANGELOG.md)

## Licence

Licensed under the MIT licence; see [`LICENSE`](LICENSE).

[ts]: https://www.npmjs.com/package/@varnir/chain-client
[py]: https://docs.varnir.site/sdk/python
[jvm]: https://docs.varnir.site/sdk/kotlin
[core]: https://docs.varnir.site/sdk/core-contract
[alcs]: https://github.com/activeledger/SDK-CSharp
[go]: https://docs.varnir.site/sdk/go
[php]: https://docs.varnir.site/sdk/php
[rust]: https://docs.varnir.site/sdk/rust
[dart]: https://docs.varnir.site/sdk/dart
[swift]: https://docs.varnir.site/sdk/swift

## Tenancy members: the shard and the optional fee cap

When this identity's own membership record names a tenancy that is live, not
stopped, signs in `membership` mode and still counts it a member (the ledger's
own rule), `TransferOnLedgerAsync` and `SendAsync` name that tenancy's one valid shard for it, so the ledger
can take the tenancy's fee in the same transaction. Anyone else (no record, a
record without the tenancy id, a revoked membership, a stopped or `live`
tenancy) sends exactly as before. A tenancy you name yourself (`tenantId`) works
as before.

The fee cap `maxTenantFee` is **optional and highly recommended**: pass the fee you
showed the user, in the asset's smallest unit.

- No cap: the send processes, unless the fee is above 3% of the amount or the
  tenancy raised its fee a few minutes ago (then it is refused until a cap is
  signed).
- Fee at or below the cap: the send processes.
- Fee above the cap: the send fails. A cap below the fee the SDK quotes is
  refused before anything is signed.

While the ledger's tag-free fee switch is off, a send the SDK tagged on its own
that the ledger refuses only for that reason is sent once more untagged, as
before (never after a transport failure, when the first send may have
committed), and the client then sends untagged for a few minutes without
reading the tenancy (in memory only; a change in the membership record ends
it). A tenancy whose fee config the SDK cannot use is sent untagged too: the
ledger decides.
