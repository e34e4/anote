using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SilentNotes.Workers;

namespace AnoteTest.Workers
{
    [TestClass]
    public class BlazorRenderGateTest
    {
        [TestCleanup]
        public void Cleanup()
        {
            BlazorRenderGate.ResumeAndFlush();
        }

        [TestMethod]
        public async Task RequestRender_DefersAndCoalescesWhilePaused_FlushesOnceOnResume()
        {
            var owner = new object();
            int callCount = 0;
            int lastValue = 0;
            var flushed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            BlazorRenderGate.Pause();
            Assert.IsTrue(BlazorRenderGate.IsPaused);

            BlazorRenderGate.RequestRender(owner, () =>
            {
                Interlocked.Increment(ref callCount);
                lastValue = 1;
                return Task.CompletedTask;
            });
            BlazorRenderGate.RequestRender(owner, () =>
            {
                Interlocked.Increment(ref callCount);
                lastValue = 2;
                flushed.TrySetResult(true);
                return Task.CompletedTask;
            });

            Assert.AreEqual(0, callCount);

            BlazorRenderGate.ResumeAndFlush();
            Assert.IsFalse(BlazorRenderGate.IsPaused);

            await flushed.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.AreEqual(1, callCount);
            Assert.AreEqual(2, lastValue);
        }

        [TestMethod]
        public async Task Unregister_DropsPendingDeferredRender()
        {
            var owner = new object();
            int callCount = 0;

            BlazorRenderGate.Pause();
            BlazorRenderGate.RequestRender(owner, () =>
            {
                Interlocked.Increment(ref callCount);
                return Task.CompletedTask;
            });
            BlazorRenderGate.Unregister(owner);

            BlazorRenderGate.ResumeAndFlush();
            await Task.Delay(50);

            Assert.AreEqual(0, callCount);
        }
    }
}
