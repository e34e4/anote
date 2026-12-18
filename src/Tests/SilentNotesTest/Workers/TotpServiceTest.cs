using System;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SilentNotes.Workers;

namespace AnoteTest.Workers
{
    [TestClass]
    public class TotpServiceTest
    {
        private static readonly DateTime At59Seconds = DateTime.UnixEpoch.AddSeconds(59);

        [TestMethod]
        public void Rfc6238Sha1At59Seconds()
        {
            const string secret = "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ";
            Assert.AreEqual("287082", TotpService.GenerateCode(secret, 30, 6, At59Seconds));
            Assert.AreEqual("94287082", TotpService.GenerateCode(secret, 30, 8, At59Seconds));
        }

        [TestMethod]
        public void Rfc6238Sha256AndSha512()
        {
            byte[] sha256 = Encoding.ASCII.GetBytes("12345678901234567890123456789012");
            byte[] sha512 = Encoding.ASCII.GetBytes("1234567890123456789012345678901234567890123456789012345678901234");
            Assert.AreEqual("46119246", TotpService.GenerateCode(sha256, 30, 8, At59Seconds, "SHA256"));
            Assert.AreEqual("90693936", TotpService.GenerateCode(sha512, 30, 8, At59Seconds, "SHA512"));
        }

        [TestMethod]
        public void ParsesOtpAuthLabelSecretAndParameters()
        {
            string uri = "otpauth://totp/ACME:ada@example.com?secret=GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ&issuer=ACME&period=45&digits=8&algorithm=SHA256";
            Assert.IsTrue(TotpService.TryParseOtpAuth(uri, out OtpAuthParseResult parsed));
            Assert.AreEqual("ACME", parsed.Issuer);
            Assert.AreEqual("ada@example.com", parsed.Account);
            Assert.AreEqual(45, parsed.Period);
            Assert.AreEqual(8, parsed.Digits);
            Assert.AreEqual("SHA256", parsed.Algorithm);
            Assert.IsTrue(parsed.IsOtpAuthUri);

            string stored = TotpService.ToStoredSecret(parsed);
            Assert.IsTrue(stored.StartsWith("otpauth://totp/", StringComparison.Ordinal));
            Assert.IsTrue(TotpService.TryParseOtpAuth(stored, out OtpAuthParseResult roundtrip));
            Assert.AreEqual("ACME", roundtrip.Issuer);
            Assert.AreEqual("ada@example.com", roundtrip.Account);
            Assert.AreEqual(45, roundtrip.Period);
            Assert.AreEqual(8, roundtrip.Digits);
            Assert.AreEqual("SHA256", roundtrip.Algorithm);
        }

        [TestMethod]
        public void OtpAuthUriUsesParsedAlgorithmWhenCallerPassesDefaults()
        {
            string uri = "otpauth://totp/ACME:ada?secret=GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ&algorithm=SHA1&digits=8&period=30";
            Assert.AreEqual("94287082", TotpService.GenerateCode(uri, 0, 0, At59Seconds));
        }

        [TestMethod]
        public void StandardSecretStoresAsBase32()
        {
            Assert.IsTrue(TotpService.TryParseOtpAuth("jbsw y3dp-ehpk 3pxp", out OtpAuthParseResult parsed));
            Assert.AreEqual("JBSWY3DPEHPK3PXP", TotpService.ToStoredSecret(parsed));
            Assert.IsFalse(parsed.IsOtpAuthUri);
        }

        [TestMethod]
        public void RejectsHotpUri()
        {
            Assert.IsFalse(TotpService.TryParseOtpAuth(
                "otpauth://hotp/ACME:ada?secret=JBSWY3DPEHPK3PXP&counter=1",
                out _));
        }
    }
}
