using System;
using System.Collections.Generic;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using SilentNotes.Models;
using SilentNotes.Services;
using SilentNotes.ViewModels;
using SilentNotes.Workers;

namespace AnoteTest.ViewModels
{
    [TestClass]
    public class CalculatorViewModelTest
    {
        private static (CalculatorViewModel vm, SettingsModel settings, Mock<ISettingsService> settingsMock) CreateViewModel(SettingsModel existingSettings = null)
        {
            var settings = existingSettings ?? new SettingsModel();
            var settingsMock = new Mock<ISettingsService>();
            settingsMock.Setup(s => s.LoadSettingsOrDefault()).Returns(settings);

            var vm = new CalculatorViewModel(CommonMocksAndStubs.LanguageService(), settingsMock.Object);
            return (vm, settings, settingsMock);
        }

        [TestMethod]
        public void BasicArithmetic_PreviewCalculateContinueAndOperatorReplacement()
        {
            var (vm, _, _) = CreateViewModel();

            vm.InputCommand.Execute("2");
            vm.InputCommand.Execute("+");
            vm.InputCommand.Execute("×"); // replaces trailing '+' with '×'
            Assert.AreEqual("2×", vm.Expression);

            vm.ClearCommand.Execute(null);
            vm.InputCommand.Execute("2");
            vm.InputCommand.Execute("+");
            vm.InputCommand.Execute("3");
            vm.InputCommand.Execute("×");
            vm.InputCommand.Execute("4");
            Assert.AreEqual("2+3×4", vm.Expression);
            Assert.AreEqual("14", vm.Result);

            vm.CalculateCommand.Execute(null);
            Assert.AreEqual("14", vm.Expression);
            Assert.AreEqual(string.Empty, vm.Result);
            Assert.AreEqual(1, vm.History.Count);
            Assert.AreEqual("2+3×4", vm.History[0].Expression);
            Assert.AreEqual("14", vm.History[0].Result);

            // Operator continues from previous result
            vm.InputCommand.Execute("+");
            vm.InputCommand.Execute("6");
            vm.CalculateCommand.Execute(null);
            Assert.AreEqual("20", vm.Expression);

            // Digit after '=' starts a new expression
            vm.InputCommand.Execute("5");
            vm.InputCommand.Execute(".");
            vm.InputCommand.Execute("."); // duplicate decimal ignored
            vm.InputCommand.Execute("5");
            Assert.AreEqual("5.5", vm.Expression);
        }

        [TestMethod]
        public void BracketsSignDeleteAndAngleMode_WorkCorrectly()
        {
            var (vm, _, _) = CreateViewModel();

            // Sign toggle on number
            vm.InputCommand.Execute("4");
            vm.InputCommand.Execute("2");
            vm.SignCommand.Execute(null);
            Assert.AreEqual("(-42", vm.Expression);
            vm.SignCommand.Execute(null);
            Assert.AreEqual("42", vm.Expression);

            // Delete removes whole function token
            vm.ClearCommand.Execute(null);
            vm.InputCommand.Execute("sin");
            Assert.AreEqual("sin(", vm.Expression);
            vm.DeleteCommand.Execute(null);
            Assert.AreEqual(string.Empty, vm.Expression);

            // Degrees vs Radians
            Assert.IsTrue(vm.UseDegrees);
            Assert.AreEqual("DEG", vm.AngleLabel);
            vm.InputCommand.Execute("sin");
            vm.InputCommand.Execute("9");
            vm.InputCommand.Execute("0");
            vm.BracketsCommand.Execute(null);
            Assert.AreEqual("sin(90)", vm.Expression);
            Assert.AreEqual("1", vm.Result);

            vm.ToggleAngleCommand.Execute(null);
            Assert.IsFalse(vm.UseDegrees);
            Assert.AreEqual("RAD", vm.AngleLabel);
            vm.ClearCommand.Execute(null);
            vm.InputCommand.Execute("sin");
            vm.InputCommand.Execute("π");
            vm.InputCommand.Execute("÷");
            vm.InputCommand.Execute("2");
            vm.BracketsCommand.Execute(null);
            Assert.AreEqual("1", vm.Result);
        }

        [TestMethod]
        public void HistoryAndVariables_PersistLoadUseAndClear()
        {
            var seedSettings = new SettingsModel
            {
                CalculatorHistory = new List<CalculatorHistoryEntryModel>
                {
                    new CalculatorHistoryEntryModel { Expression = "1+1", Result = "2" }
                },
                CalculatorVariables = new List<CalculatorVariableEntryModel>
                {
                    new CalculatorVariableEntryModel { Name = "rate", Value = 10 }
                },
            };

            var (vm, settings, settingsMock) = CreateViewModel(seedSettings);
            Assert.IsTrue(vm.HasHistory);
            Assert.AreEqual(1, vm.History.Count);
            Assert.IsTrue(vm.HasVariables);
            Assert.AreEqual(1, vm.Variables.Count);

            // Use history entry
            vm.UseHistoryCommand.Execute(vm.History[0]);
            Assert.AreEqual("1+1", vm.Expression);

            // Save new variable referencing existing variable
            vm.VariableName = "tax";
            vm.VariableValue = "rate*2";
            vm.SaveVariableCommand.Execute(null);
            Assert.AreEqual(2, vm.Variables.Count);
            Assert.AreEqual(2, settings.CalculatorVariables.Count);

            // Evaluate expression using saved variable
            vm.ClearCommand.Execute(null);
            vm.UseVariableCommand.Execute(vm.Variables[1]); // "tax" (sorted alphabetically: rate, tax)
            vm.InputCommand.Execute("+");
            vm.InputCommand.Execute("5");
            vm.CalculateCommand.Execute(null);
            Assert.AreEqual("25", vm.Expression);

            // Delete variable & clear history
            vm.DeleteVariableCommand.Execute(vm.Variables[0]);
            Assert.AreEqual(1, vm.Variables.Count);

            vm.ClearHistoryCommand.Execute(null);
            Assert.IsFalse(vm.HasHistory);
            settingsMock.Verify(s => s.TrySaveSettingsToLocalDevice(settings), Times.AtLeastOnce);
        }

        [TestMethod]
        public void ConvertersAndCustomRates_ComputeExpectedOutputs()
        {
            var (vm, _, _) = CreateViewModel();

            // Physics: length m -> km
            vm.ConverterCategory = UnitConverterEngine.ConverterCategory.Physics;
            vm.PhysicsGroupId = "length";
            vm.FromUnitId = "m";
            vm.ToUnitId = "km";
            vm.ConverterInput = "1500";
            Assert.AreEqual("1.5", vm.ConverterOutput);

            // Temperature: 0 C -> 32 F
            vm.PhysicsGroupId = System.Linq.Enumerable.First(vm.PhysicsGroups, g => g.IsTemperature).Id;
            vm.FromUnitId = "C";
            vm.ToUnitId = "F";
            vm.ConverterInput = "0";
            Assert.AreEqual("32", vm.ConverterOutput);

            // Custom currency rate & custom rate profile
            vm.CustomCurrencyCode = "xyz";
            vm.CustomCurrencyUsdRate = "2";
            vm.SaveCustomCurrencyCommand.Execute(null);
            Assert.IsTrue(vm.HasCustomCurrencyRates);
            Assert.AreEqual("XYZ", vm.CustomCurrencyRates[0].Code);

            vm.CustomProfileName = "Power";
            vm.CustomProfileBaseLabel = "kWh";
            vm.CustomProfileQuoteLabel = "USD";
            vm.CustomProfileRate = "0.25";
            vm.SaveCustomRateProfileCommand.Execute(null);
            Assert.IsTrue(vm.HasCustomRateProfiles);

            vm.SelectedCustomRateProfileId = vm.CustomRateProfiles[0].Id;
            vm.ConverterInput = "100";
            Assert.AreEqual("25", vm.CustomRateOutput);

            // Computer science: base conversion 255 (base 10 -> base 16 = 0FF)
            vm.SetConverterCategoryCommand.Execute(UnitConverterEngine.ConverterCategory.ComputerScience);
            vm.CsTool = "base";
            vm.NumberFromBase = 10;
            vm.NumberToBase = 16;
            vm.ConverterInput = "255";
            Assert.AreEqual("0FF", vm.ConverterOutput);

            // Networking: CIDR analysis
            vm.SetConverterCategoryCommand.Execute(UnitConverterEngine.ConverterCategory.Networking);
            vm.NetworkInput = "192.168.1.0/24";
            StringAssert.Contains(vm.ConverterOutput, "192.168.1.0");
            StringAssert.Contains(vm.ConverterOutput, "254");
        }

        [TestMethod]
        public void DateMode_ComputesIntervalAndShiftsDate()
        {
            var (vm, _, _) = CreateViewModel();

            vm.IsDateMode = true;
            vm.DateFrom = "2026-01-01";
            vm.DateTo = "2026-01-11";
            StringAssert.Contains(vm.DateResult, "10");

            vm.DateAmount = "5";
            vm.DateUnit = "d";
            vm.ShiftDateCommand.Execute(null);
            Assert.AreEqual("2026-01-06T00:00", vm.DateTo);
        }
    }
}
