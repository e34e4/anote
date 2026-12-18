using Microsoft.VisualStudio.TestTools.UnitTesting;
using SilentNotes.Workers;

namespace AnoteTest.Workers
{
    [TestClass]
    public class SmsOtpExtractorTest
    {
        [TestMethod]
        public void ExtractsCodeNextToKeyword()
        {
            Assert.AreEqual("123456", SmsOtpExtractor.TryExtract("Your verification code is 123456"));
            Assert.AreEqual("4821", SmsOtpExtractor.TryExtract("OTP: 4821"));
            Assert.AreEqual("847291", SmsOtpExtractor.TryExtract("Ваш код 847291"));
            Assert.AreEqual("908172", SmsOtpExtractor.TryExtract("The PIN is 908172"));
            Assert.AreEqual("12345678", SmsOtpExtractor.TryExtract("password: 12345678"));
        }

        [TestMethod]
        public void PrefersTheCodeClosestToTheKeyword()
        {
            Assert.AreEqual("123456", SmsOtpExtractor.TryExtract("Your code is 123456. Ref 998877"));
            Assert.AreEqual("123456", SmsOtpExtractor.TryExtract("OTP 123 456"));
        }

        [TestMethod]
        public void ExtractsAMessageThatIsOnlyTheCode()
        {
            Assert.AreEqual("482913", SmsOtpExtractor.TryExtract("482913"));
            Assert.AreEqual("123456", SmsOtpExtractor.TryExtract("G-123456"));
            Assert.AreEqual("12345678", SmsOtpExtractor.TryExtract("1234 5678"));
        }

        [TestMethod]
        public void IgnoresYearsPhonesAndUnrelatedNumbers()
        {
            Assert.IsNull(SmsOtpExtractor.TryExtract("Meeting in 2024"));
            Assert.IsNull(SmsOtpExtractor.TryExtract("Call +1 415 555 0132"));
            Assert.IsNull(SmsOtpExtractor.TryExtract("Order 12345 shipped today"));
            Assert.IsNull(SmsOtpExtractor.TryExtract(null));
            Assert.IsNull(SmsOtpExtractor.TryExtract("   "));
            Assert.IsNull(SmsOtpExtractor.TryExtract("1234 and 5678"));
        }

        [TestMethod]
        public void KeywordCanSelectAYearShapedCode()
        {
            Assert.AreEqual("2024", SmsOtpExtractor.TryExtract("code 2024"));
        }
    }
}
