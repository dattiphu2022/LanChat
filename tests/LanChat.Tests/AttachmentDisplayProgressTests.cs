using System.Diagnostics;
using LanChat.Application;
using LanChat.WinForms.Controls;
using Xunit;

namespace LanChat.Tests;

public sealed class AttachmentDisplayProgressTests
{
    [Fact]
    public void BlockedDispatcherCoalescesBytesWithoutReorderingTransitionsOrFinalCount()
    {
        var ui = new Pump();
        var seen = new List<FileProgress>();
        long t = 0;
        using var progress = new AttachmentDisplayProgress(seen.Add, ui, () => t);
        progress.Report(new(0, 10001, AttachmentPhase.Connecting));
        for (int i=1; i<=10000; i++)
        {
            t += Stopwatch.Frequency;
            progress.Report(new(i,10001));
        }
        Assert.Single(ui.Messages); // One post, buffering connecting, first payload and latest intermediate.
        progress.Report(new(10001,10001));
        progress.Report(new(10001,10001,AttachmentPhase.Verifying));
        ui.Drain();
        Assert.Equal(new long[]{0,1,10000,10001,10001},seen.Select(x=>x.Completed));
        Assert.Equal(AttachmentPhase.Verifying,seen.Last().Phase);
    }

    [Fact]
    public void ProgressIsIndependentPerTransferThrottledAndLateCallbacksIgnoredAfterDispose()
    {
        var ui = new Pump(); int a=0,b=0; long t=0;
        using var first=new AttachmentDisplayProgress(_=>a++,ui,()=>t);
        using var second=new AttachmentDisplayProgress(_=>b++,ui,()=>t);
        for(int i=0;i<1000;i++)
        {
            t=i*Stopwatch.Frequency/1000;
            first.Report(new(i,2000)); second.Report(new(i,2000));
            ui.Drain();
        }
        Assert.InRange(a,9,11); Assert.Equal(a,b);
        t+=Stopwatch.Frequency; first.Report(new(1001,2000)); second.Report(new(1001,2000));
        first.Dispose(); int old=a; ui.Drain();
        Assert.Equal(old,a); Assert.Equal(a+1,b);
    }

    [Fact]
    public void SavingAndForwardingKeepDistinctFilesAndDestinationsEvenWithSameCounters()
    {
        var ui = new Pump();
        var saved = new List<AttachmentSaveProgress>(); var sent = new List<ForwardProgress>();
        using var save = new AttachmentSaveDisplayProgress(saved.Add, ui, () => 0);
        using var forward = new AttachmentForwardDisplayProgress(sent.Add, ui, () => 0);
        foreach (var i in new[] { 1, 2 })
        {
            save.Report(new(i,2,"same.bin")); forward.Report(new(i,2,"Máy "+i));
            save.Report(new(i,2,"same.bin",new(0,1024))); forward.Report(new(i,2,"Máy "+i,new(0,1024)));
            for(int n=1;n<=1024;n++)
            {
                save.Report(new(i,2,"same.bin",new(n,1024))); forward.Report(new(i,2,"Máy "+i,new(n,1024)));
            }
        }
        ui.Drain();
        Assert.Equal(new[]{1,1,1,2,2,2},saved.Select(x=>x.Index));
        Assert.Equal(new[]{1,1,1,2,2,2},sent.Select(x=>x.Completed));
        Assert.Equal(1024,saved.Last().Bytes!.Completed); Assert.Equal(1024,sent.Last().File!.Completed);
    }

    [Fact]
    public void BlockedDispatcherBoundsBurstOfDistinctPhasesFilesAndDestinations()
    {
        var ui = new Pump();
        var seen = new List<AttachmentSaveProgress>();
        using var save = new AttachmentSaveDisplayProgress(seen.Add, ui, () => 0);
        const int count = 100000;
        for (int i = 1; i <= count; i++)
        {
            save.Report(new(i, count, "sample.bin", new(0, 1, AttachmentPhase.Preparing)));
            save.Report(new(i, count, "sample.bin", new(1, 1, AttachmentPhase.Saving)));
        }
        Assert.Single(ui.Messages);
        ui.Drain();
        Assert.InRange(seen.Count, 1, BoundedDisplayProgress<AttachmentSaveProgress>.MaxBufferedSamples);
        Assert.Equal(count, seen.Last().Index);
        Assert.Equal(1L, seen.Last().Bytes!.Completed);
        Assert.True(seen.Zip(seen.Skip(1), (a, b) => a.Index <= b.Index).All(x => x));
    }

    [Fact]
    public void ReportsDuringDeliveryScheduleAtMostOneFollowupAndDisposalSuppressesQueuedSamples()
    {
        var ui = new Pump();
        var seen = new List<long>();
        AttachmentDisplayProgress? progress = null;
        progress = new AttachmentDisplayProgress(p =>
        {
            seen.Add(p.Completed);
            if (p.Completed == 0)
            {
                progress!.Report(new(1, 1));
                progress.Report(new(1, 1, AttachmentPhase.Verifying));
                Assert.Empty(ui.Messages);
            }
            if (p.Completed == 1) progress!.Dispose();
        }, ui, () => 0);
        using (progress)
        {
            progress.Report(new(0, 1, AttachmentPhase.Connecting));
            ui.Drain();
            Assert.Equal(new long[] { 0, 1 }, seen);
            Assert.Empty(ui.Messages);
        }
    }

    [Fact]
    public void ClosedDispatcherDoesNotFailOrRetainTransferReports()
    {
        var dispatcher = new ClosedDispatcher();
        using var progress = new AttachmentDisplayProgress(_ => throw new Exception("A closed UI must not receive callbacks."), dispatcher);
        for (var i = 0; i < 100; i++) progress.Report(new(i, 100));
        Assert.Equal(1, dispatcher.Attempts);
    }

    private sealed class ClosedDispatcher : SynchronizationContext
    {
        internal int Attempts;
        public override void Post(SendOrPostCallback d, object? state)
        {
            Attempts++;
            throw new System.ComponentModel.InvalidAsynchronousStateException();
        }
    }
    private sealed class Pump : SynchronizationContext
    {
        internal readonly Queue<(SendOrPostCallback Callback, object? State)> Messages = new();
        public override void Post(SendOrPostCallback d,object? state) => Messages.Enqueue((d,state));
        internal void Drain(){ while(Messages.Count>0){var entry=Messages.Dequeue();entry.Callback(entry.State);} }
    }
}
