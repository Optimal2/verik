// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Text.Json;
using Vdo.Register.Abstractions;
using Vdo.Register.ScooterCoin;

namespace Vdo.Demo;

internal sealed partial class DemoRuntime
{
    internal async Task<DemoAction> SwitchAdapterAsync(string adapter, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!DemoOptions.IsSupportedAdapter(adapter))
            {
                throw new DemoRequestException(StatusCodes.Status400BadRequest, "invalid_arguments", "Okänd registeradapter.");
            }

            if (adapter == "postgresql" && !_options.PostgreSqlConfigured)
            {
                throw new DemoRequestException(
                    StatusCodes.Status409Conflict,
                    "register_unavailable",
                    "PostgreSQL kräver en uttrycklig lokal anslutningskonfiguration i demo-värden.");
            }

            _options = _options with { Adapter = adapter };
            await RestartSessionCoreAsync(cancellationToken).ConfigureAwait(false);
            return new DemoAction(BuildState(), DemoJson.Element(new { reset = true, adapter }), []);
        }
        finally
        {
            _ = _gate.Release();
        }
    }

    internal async Task<DemoAction> MineScooterCoinBlockAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            RequireOnlineAndReady();
            _ = RequireObjectAndHead();
            var simulator = RequireScooterCoinSimulator();
            var tip = simulator.MineBlock();
            await RefreshObjectAsync(cancellationToken).ConfigureAwait(false);
            await RefreshReceiptAsync(cancellationToken).ConfigureAwait(false);
            return new DemoAction(BuildState(), DemoJson.Element(new { operation = "mine", tip }), []);
        }
        finally
        {
            _ = _gate.Release();
        }
    }

    internal async Task<DemoAction> ReorganiseScooterCoinTipAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            RequireOnlineAndReady();
            _ = RequireObjectAndHead();
            await RefreshReceiptAsync(cancellationToken).ConfigureAwait(false);
            var details = _lastReceipt!.Value.GetProperty("details");
            var blockCount = details.GetProperty("confirmation_depth").GetInt32();
            if (blockCount < 1 || details.GetProperty("block_hash").ValueKind == JsonValueKind.Null)
            {
                throw new DemoRequestException(
                    StatusCodes.Status409Conflict,
                    "invalid_event",
                    "Det aktuella ankaret måste finnas i ett simulerat block före en reorg.");
            }

            var simulator = RequireScooterCoinSimulator();
            var tip = simulator.ReorganizeTip(blockCount);
            await RefreshObjectAsync(cancellationToken).ConfigureAwait(false);
            await RefreshReceiptAsync(cancellationToken).ConfigureAwait(false);
            return new DemoAction(BuildState(), DemoJson.Element(new { operation = "reorganise", orphaned_blocks = blockCount, tip }), []);
        }
        finally
        {
            _ = _gate.Release();
        }
    }

    private SimulatedScooterCoinChain RequireScooterCoinSimulator()
    {
        if (_register?.Adapter != "scootercoin")
        {
            throw new DemoRequestException(StatusCodes.Status409Conflict, "invalid_event", "Simuleringsmanövern kräver ScooterCoin-adaptern.");
        }

        return RequireService().Services.GetService<SimulatedScooterCoinChain>() ??
            throw new DemoRequestException(StatusCodes.Status409Conflict, "register_unavailable", "ScooterCoin-simulatorn är inte tillgänglig.");
    }

    private async Task RefreshReceiptAsync(CancellationToken cancellationToken)
    {
        var (value, head) = RequireObjectAndHead();
        var register = RequireService().Services.GetRequiredService<IRegister>();
        var receipt = await register.GetReceipt(value.ObjectId, head.EventHash, cancellationToken).ConfigureAwait(false);
        _lastReceipt = DemoJson.Element(receipt);
    }

    private DemoAdapterChoice[] AdapterChoices() =>
    [
        new("memory", "adapter.memory", true, null),
        new("scootercoin", "adapter.scootercoin", true, null),
        new("fabric", "adapter.fabric", true, null),
        new(
            "postgresql",
            "adapter.postgresql",
            _options.PostgreSqlConfigured,
            _options.PostgreSqlConfigured ? null : "adapter.postgresql.disabled"),
    ];

    private DemoReceiptView? BuildReceiptView()
    {
        if (_lastReceipt is not { } receipt || _register is null)
        {
            return null;
        }

        var details = receipt.GetProperty("details");
        var fields = new List<DemoReceiptField>();
        switch (_register.Adapter)
        {
            case "scootercoin":
                fields.AddRange([
                    Field("receipt.transaction", Text(details, "txid")),
                    Field("receipt.blockHeight", Text(details, "block_height")),
                    Field("receipt.blockHash", Text(details, "block_hash")),
                    Field(
                        "receipt.confirmations",
                        $"{Text(details, "confirmation_depth")} / {Text(details, "required_confirmation_depth")}"),
                    Field("receipt.merkleBranchLength", details.GetProperty("merkle_branch").GetArrayLength().ToString(System.Globalization.CultureInfo.InvariantCulture)),
                ]);
                break;
            case "fabric":
                fields.AddRange([
                    Field("receipt.transaction", Text(details, "txid")),
                    Field("receipt.validationCode", Text(details, "validation_code")),
                    Field("receipt.blockNumber", Text(details, "block_number")),
                    Field("receipt.endorsingOrganisations", StringArray(details, "endorsing_organizations")),
                ]);
                break;
            case "postgresql":
                fields.Add(Field("receipt.isolation", Text(details, "isolation")));
                break;
            case "memory":
                fields.Add(Field("receipt.testOnly", Text(details, "test_only")));
                break;
        }

        fields.Add(Field("receipt.observedAt", Text(receipt, "observed_at")));
        fields.Add(Field("receipt.signatureKey", Text(receipt.GetProperty("receipt_signature"), "key_id")));
        return new DemoReceiptView(
            _register.Adapter,
            receipt.GetProperty("status").GetString()!,
            $"receipt.{_register.Adapter}.description",
            fields,
            receipt);
    }

    private static DemoReceiptField Field(string labelKey, string? value) => new(labelKey, value);

    private static string? Text(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        return value.ValueKind == JsonValueKind.String ? value.GetString() : value.ToString();
    }

    private static string StringArray(JsonElement element, string property) =>
        string.Join(", ", element.GetProperty(property).EnumerateArray().Select(item => item.GetString()));
}
