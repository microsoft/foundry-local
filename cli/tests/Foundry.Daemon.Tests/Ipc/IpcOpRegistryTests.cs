// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Errors;
using Foundry.Daemon.Ipc;

namespace Foundry.Daemon.Tests.Ipc;

[Trait("Category", "Unit")]
public class IpcOpRegistryTests
{
    [Theory]
    [InlineData(IpcOpRegistry.DaemonStatus, DaemonState.Bootstrap, AdmitDecision.Admit)]
    [InlineData(IpcOpRegistry.DaemonStatus, DaemonState.Initializing, AdmitDecision.Admit)]
    [InlineData(IpcOpRegistry.DaemonStatus, DaemonState.Ready, AdmitDecision.Admit)]
    [InlineData(IpcOpRegistry.DaemonStatus, DaemonState.Stopping, AdmitDecision.Admit)]
    [InlineData(IpcOpRegistry.DaemonStatus, DaemonState.Failed, AdmitDecision.Admit)]
    public void DaemonStatus_is_admitted_in_every_state(string opId, DaemonState state, AdmitDecision expected)
    {
        Assert.Equal(expected, IpcOpRegistry.Decide(state, opId));
    }

    [Fact]
    public void DaemonShutdown_is_rejected_in_Failed_state()
    {
        Assert.Equal(AdmitDecision.RejectFailed, IpcOpRegistry.Decide(DaemonState.Failed, IpcOpRegistry.DaemonShutdown));
    }

    [Fact]
    public void DaemonShutdown_is_admitted_in_Stopping_state()
    {
        // The only way to ask a stopping daemon to wind down explicitly
        // remains valid in Stopping.
        Assert.Equal(AdmitDecision.Admit, IpcOpRegistry.Decide(DaemonState.Stopping, IpcOpRegistry.DaemonShutdown));
    }

    [Fact]
    public void DaemonStartupSubscribe_is_rejected_in_Stopping_state()
    {
        Assert.Equal(AdmitDecision.RejectShuttingDown, IpcOpRegistry.Decide(DaemonState.Stopping, IpcOpRegistry.DaemonStartupSubscribe));
    }

    [Fact]
    public void DaemonStartupSubscribe_is_admitted_in_Failed_state_for_diagnostic_replay()
    {
        // The dispatcher will use this slot to send back the cached
        // diagnostic; the registry just admits it.
        Assert.Equal(AdmitDecision.Admit, IpcOpRegistry.Decide(DaemonState.Failed, IpcOpRegistry.DaemonStartupSubscribe));
    }

    [Theory]
    [InlineData(DaemonState.Bootstrap, AdmitDecision.RejectNotReady)]
    [InlineData(DaemonState.Initializing, AdmitDecision.RejectNotReady)]
    [InlineData(DaemonState.Ready, AdmitDecision.Admit)]
    [InlineData(DaemonState.Stopping, AdmitDecision.RejectShuttingDown)]
    [InlineData(DaemonState.Failed, AdmitDecision.RejectFailed)]
    public void Sdk_ops_are_admitted_only_in_Ready(DaemonState state, AdmitDecision expected)
    {
        Assert.Equal(expected, IpcOpRegistry.Decide(state, IpcOpRegistry.CatalogList));
    }

    [Fact]
    public void Unknown_op_id_returns_UnknownOp()
    {
        Assert.Equal(AdmitDecision.UnknownOp, IpcOpRegistry.Decide(DaemonState.Ready, "no.such.op"));
    }

    [Theory]
    [InlineData(IpcOpRegistry.AudioTranscribeFile)]
    [InlineData(IpcOpRegistry.AudioLiveOpen)]
    [InlineData(IpcOpRegistry.AudioLiveAppend)]
    [InlineData(IpcOpRegistry.AudioLiveStop)]
    [InlineData(IpcOpRegistry.AudioLiveEvents)]
    [InlineData(IpcOpRegistry.AudioLiveSupported)]
    public void Audio_ops_are_registered_as_Sdk_family_ReadyOnly(string opId)
    {
        Assert.True(IpcOpRegistry.KnownOps.TryGetValue(opId, out var descriptor));
        Assert.Equal(OpFamily.Sdk, descriptor!.Family);
        Assert.Single(descriptor.AllowInStates);
        Assert.Contains(DaemonState.Ready, descriptor.AllowInStates);
    }

    [Theory]
    [InlineData(DaemonState.Bootstrap, AdmitDecision.RejectNotReady)]
    [InlineData(DaemonState.Initializing, AdmitDecision.RejectNotReady)]
    [InlineData(DaemonState.Ready, AdmitDecision.Admit)]
    [InlineData(DaemonState.Stopping, AdmitDecision.RejectShuttingDown)]
    [InlineData(DaemonState.Failed, AdmitDecision.RejectFailed)]
    public void Audio_ops_decision_matches_state(DaemonState state, AdmitDecision expected)
    {
        Assert.Equal(expected, IpcOpRegistry.Decide(state, IpcOpRegistry.AudioLiveOpen));
        Assert.Equal(expected, IpcOpRegistry.Decide(state, IpcOpRegistry.AudioTranscribeFile));
    }

    [Fact]
    public void All_known_ops_have_an_OpDescriptor_with_at_least_one_admit_state()
    {
        // Dead rows in the matrix would silently break ops — guard against
        // that with a structural test.
        Assert.NotEmpty(IpcOpRegistry.KnownOps);
        foreach (var (opId, descriptor) in IpcOpRegistry.KnownOps)
        {
            Assert.NotNull(descriptor.AllowInStates);
            Assert.True(descriptor.AllowInStates.Count > 0,
                $"Op '{opId}' has an empty AllowInStates set, which would make it permanently un-dispatchable.");
        }
    }

    [Fact]
    public void ResponsesComplete_is_registered_as_Sdk_family_ReadyOnly()
    {
        Assert.True(IpcOpRegistry.KnownOps.TryGetValue(IpcOpRegistry.ResponsesComplete, out var descriptor));
        Assert.Equal(OpFamily.Sdk, descriptor!.Family);
        Assert.Single(descriptor.AllowInStates);
        Assert.Contains(DaemonState.Ready, descriptor.AllowInStates);
    }

    [Fact]
    public void ResponsesDelete_is_registered_as_Sdk_family_ReadyOnly()
    {
        Assert.True(IpcOpRegistry.KnownOps.TryGetValue(IpcOpRegistry.ResponsesDelete, out var descriptor));
        Assert.Equal(OpFamily.Sdk, descriptor!.Family);
        Assert.Single(descriptor.AllowInStates);
        Assert.Contains(DaemonState.Ready, descriptor.AllowInStates);
    }
}
