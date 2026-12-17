using System.Collections.Generic;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SilentNotes.Models;

namespace AnoteTest.Models
{
    [TestClass]
    public class SettingsModelTest
    {
        [TestMethod]
        public void NewModelHasRevisionSet()
        {
            SettingsModel model = new SettingsModel();
            Assert.AreEqual(SettingsModel.NewestSupportedRevision, model.Revision);
        }

        [TestMethod]
        public void SettingTransferCodeAddsCurrentCodeToHistory()
        {
            SettingsModel model = new SettingsModel();

            model.TransferCode = "a";
            Assert.AreEqual("a", model.TransferCode);
            Assert.AreEqual(0, model.TransferCodeHistory.Count);

            model.TransferCode = "b";
            Assert.AreEqual("b", model.TransferCode);
            Assert.AreEqual(1, model.TransferCodeHistory.Count);
            Assert.AreEqual("a", model.TransferCodeHistory[0]);

            model.TransferCode = "c";
            Assert.AreEqual("c", model.TransferCode);
            Assert.AreEqual(2, model.TransferCodeHistory.Count);
            Assert.AreEqual("b", model.TransferCodeHistory[0]);
            Assert.AreEqual("a", model.TransferCodeHistory[1]);
        }

        [TestMethod]
        public void GetEffectiveMainTabOrderUsesDefaultWhenUnset()
        {
            SettingsModel model = new SettingsModel();
            CollectionAssert.AreEqual(SettingsModel.GetDefaultMainTabOrder(), model.GetEffectiveMainTabOrder());
        }

        [TestMethod]
        public void GetEffectiveMainTabOrderUsesCustomOrderWhenValid()
        {
            SettingsModel model = new SettingsModel();
            List<int> reversed = SettingsModel.GetDefaultMainTabOrder();
            reversed.Reverse();
            model.MainTabOrder = reversed;

            CollectionAssert.AreEqual(
                SettingsModel.PinVoiceTabFirst(new List<int>(reversed)),
                model.GetEffectiveMainTabOrder());
        }

        [TestMethod]
        public void GetEffectiveMainTabOrderFallsBackWhenInvalid()
        {
            SettingsModel model = new SettingsModel();
            model.MainTabOrder = new List<int> { 0, 1, 2 };

            CollectionAssert.AreEqual(SettingsModel.GetDefaultMainTabOrder(), model.GetEffectiveMainTabOrder());
        }

        [TestMethod]
        public void GetDefaultMainTabOrderContainsAllMainTabsOnce()
        {
            List<int> order = SettingsModel.GetDefaultMainTabOrder();
            Assert.AreEqual(MainViewTabCatalog.TabCount, order.Count);
            Assert.AreEqual(MainViewTabCatalog.TabCount, order.Distinct().Count());
        }

        [TestMethod]
        public void GetVisibleMainTabOrderExcludesHiddenTabs()
        {
            SettingsModel model = new SettingsModel();
            model.HiddenMainTabs.Add(17); // Telegram
            model.HiddenMainTabs.Add(13); // Mail
            model.HiddenMainTabs.Add(18); // RSS

            List<int> visible = model.GetVisibleMainTabOrder();
            Assert.AreEqual(MainViewTabCatalog.TabCount - 3, visible.Count);
            Assert.IsFalse(visible.Contains(17));
            Assert.IsFalse(visible.Contains(13));
            Assert.IsFalse(visible.Contains(18));
            Assert.IsTrue(visible.Contains(0));
            Assert.IsTrue(model.IsMainTabHidden(17));
            Assert.IsFalse(model.IsMainTabHidden(1));
        }

        [TestMethod]
        public void NotesTabCannotBeHidden()
        {
            SettingsModel model = new SettingsModel();
            model.HiddenMainTabs.Add(0);

            Assert.IsFalse(SettingsModel.CanHideMainTab(0));
            Assert.IsFalse(model.IsMainTabHidden(0));
            Assert.IsTrue(model.GetVisibleMainTabOrder().Contains(0));
        }

        [TestMethod]
        public void HiddenMainTabsPreservesCustomOrderOfVisibleTabs()
        {
            SettingsModel model = new SettingsModel();
            List<int> reversed = SettingsModel.GetDefaultMainTabOrder();
            reversed.Reverse();
            model.MainTabOrder = reversed;
            model.HiddenMainTabs.Add(11); // Dialer
            model.HiddenMainTabs.Add(20); // Voice

            List<int> expected = model.GetEffectiveMainTabOrder()
                .Where(tab => tab != 11 && tab != 20)
                .ToList();
            CollectionAssert.AreEqual(expected, model.GetVisibleMainTabOrder());
        }

        [TestMethod]
        public void SettingTransferCodeFromHistoryRemovesHistoryEntry()
        {
            SettingsModel model = new SettingsModel();

            model.TransferCode = "a";
            model.TransferCodeHistory.Add("y");
            model.TransferCodeHistory.Add("z");

            model.TransferCode = "y";
            Assert.AreEqual("y", model.TransferCode);
            Assert.AreEqual(2, model.TransferCodeHistory.Count);
            Assert.AreEqual("a", model.TransferCodeHistory[0]);
            Assert.AreEqual("z", model.TransferCodeHistory[1]);
        }
    }
}
