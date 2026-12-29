using System;
using System.IO;
using System.Text.Json;

namespace Varnir.Sdk.Tests
{
    /// <summary>
    /// The shared golden vectors, loaded once.
    /// </summary>
    /// <remarks>
    /// <c>core.json</c> is generated FROM <c>@varnir/chain-client</c> and is
    /// <b>the same file the Python and Kotlin SDKs read</b> - copied in from
    /// the Python SDK at build time rather than duplicated in this
    /// tree, so there is exactly one set of vectors and all four implementations
    /// are pinned to it.
    /// </remarks>
    internal static class Vectors
    {
        private static readonly Lazy<JsonElement> Root = new Lazy<JsonElement>(() => Load("core.json"));
        private static readonly Lazy<JsonElement> FailoverRoot = new Lazy<JsonElement>(() => Load("failover.json"));
        private static readonly Lazy<JsonElement> ReadbackRoot = new Lazy<JsonElement>(() => Load("readback.json"));

        private static readonly Lazy<JsonElement> TenantTagRoot = new Lazy<JsonElement>(() => Load("tenant-tag.json"));

        private static readonly Lazy<JsonElement> DepositFeeRoot = new Lazy<JsonElement>(() => Load("deposit-fee.json"));

        /// <summary>A group of <c>deposit-fee.json</c> (quotes, charged, parses).</summary>
        internal static JsonElement DepositFee(string group) => DepositFeeRoot.Value.GetProperty(group);

        private static JsonElement Load(string fileName)
        {
            var path = Path.Combine(AppContext.BaseDirectory, fileName);
            if (!File.Exists(path))
            {
                throw new FileNotFoundException(
                    fileName + " missing. It is copied from the Python SDK at build time - " +
                    "see the comment in Varnir.Sdk.Tests.csproj.", path);
            }

            using var document = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions { MaxDepth = 4096 });
            return document.RootElement.Clone();
        }

        /// <summary>The quorum node-read cases from <c>tenant-tag.json</c>.</summary>
        internal static JsonElement NodeReadCases => TenantTagRoot.Value.GetProperty("nodeReads");

        /// <summary>The membership-transfer builder cases from <c>tenant-tag.json</c>.</summary>
        internal static JsonElement TenantBuildCases => TenantTagRoot.Value.GetProperty("builds");

        /// <summary>tenant-tag.json's tag-free fee sections (identityTenancy, switchOffRefusals, escrowShards, feeShapes).</summary>
        internal static JsonElement TenantTagSection(string name) => TenantTagRoot.Value.GetProperty(name);

        /// <summary>Serialisation limits wide enough for the vectors'' 512-deep documents.</summary>
        internal static readonly JsonSerializerOptions Deep = new JsonSerializerOptions { MaxDepth = 4096 };

        internal static JsonElement Section(string name) => Root.Value.GetProperty(name);

        /// <summary>The node-failover cases from <c>failover.json</c> (afterTransportFailure).</summary>
        internal static JsonElement FailoverCases => FailoverRoot.Value.GetProperty("cases");
        internal static JsonElement MarketOrderCases => FailoverRoot.Value.GetProperty("marketOrders");

        /// <summary>The read-after-write cases from <c>readback.json</c> (OUTCOME_UNKNOWN).</summary>
        internal static JsonElement ReadbackCases => ReadbackRoot.Value.GetProperty("cases");
    }
}
