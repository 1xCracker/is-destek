using System.Security.Cryptography;
using Shared;

namespace Shared.Tests;

public class Spake2Tests
{
    [Fact]
    public void Client_and_server_derive_same_key_with_same_code()
    {
        var c = new Spake2("123456789", isClient: true);
        var s = new Spake2("123456789", isClient: false);
        var key1 = c.Finish(s.Start()); var key2 = s.Finish(c.Start());
        Assert.Equal(key1.Key, key2.Key);
        Assert.Equal(32, key1.Key.Length);
    }

    [Fact]
    public void Matching_code_confirmation_tags_verify_both_ways()
    {
        var c = new Spake2("000000042", isClient: true);
        var s = new Spake2("000000042", isClient: false);
        var rc = c.Finish(s.Start()); var rs = s.Finish(c.Start());
        Assert.NotEqual(rc.ConfirmationTag, rs.ConfirmationTag); // cA != cB
        Assert.True(c.VerifyPeerConfirmation(rs.ConfirmationTag));
        Assert.True(s.VerifyPeerConfirmation(rc.ConfirmationTag));
    }

    [Fact]
    public void Wrong_code_yields_different_key()
    {
        var c = new Spake2("123456789", isClient: true);
        var s = new Spake2("123456780", isClient: false);
        var rc = c.Finish(s.Start()); var rs = s.Finish(c.Start());
        Assert.NotEqual(rc.Key, rs.Key);
        Assert.False(c.VerifyPeerConfirmation(rs.ConfirmationTag));
        Assert.False(s.VerifyPeerConfirmation(rc.ConfirmationTag));
    }

    [Fact]
    public void Two_clients_do_not_agree()
    {
        // Both sides using the same role (M) must not interoperate.
        var a = new Spake2("123456789", isClient: true);
        var b = new Spake2("123456789", isClient: true);
        var ra = a.Finish(b.Start()); var rb = b.Finish(a.Start());
        Assert.NotEqual(ra.Key, rb.Key);
    }

    [Fact]
    public void Fresh_randomness_each_run()
    {
        var a = new Spake2("123456789", isClient: true);
        var b = new Spake2("123456789", isClient: true);
        Assert.NotEqual(a.Start(), b.Start());
    }

    [Theory]
    [InlineData("12345678")]
    [InlineData("1234567890")]
    [InlineData("12345678a")]
    [InlineData("")]
    public void Invalid_code_format_rejected(string code)
        => Assert.Throws<ArgumentException>(() => new Spake2(code, isClient: true));

    [Fact]
    public void Peer_message_with_wrong_length_rejected()
    {
        var c = new Spake2("123456789", isClient: true);
        Assert.Throws<CryptographicException>(() => c.Finish(new byte[64]));
    }

    [Fact]
    public void Peer_message_compressed_encoding_rejected()
    {
        var c = new Spake2("123456789", isClient: true);
        Assert.Throws<CryptographicException>(() => c.Finish(Convert.FromHexString(RfcVector.M)));
    }

    [Fact]
    public void Peer_point_not_on_curve_rejected()
    {
        var c = new Spake2("123456789", isClient: true);
        var bad = Convert.FromHexString(RfcVector.PB);
        bad[^1] ^= 1; // y no longer satisfies the curve equation
        Assert.Throws<CryptographicException>(() => c.Finish(bad));
    }

    [Fact]
    public void Peer_point_at_infinity_rejected()
    {
        var c = new Spake2("123456789", isClient: true);
        var inf = new byte[65]; inf[0] = 0x04;
        Assert.Throws<CryptographicException>(() => c.Finish(inf));
        Assert.Throws<CryptographicException>(() => c.Finish(new byte[] { 0x00 }));
    }

    [Fact]
    public void Finish_twice_throws()
    {
        var c = new Spake2("123456789", isClient: true);
        var s = new Spake2("123456789", isClient: false);
        c.Finish(s.Start());
        Assert.Throws<InvalidOperationException>(() => c.Finish(s.Start()));
    }

    [Fact]
    public void Verify_before_finish_throws()
    {
        var c = new Spake2("123456789", isClient: true);
        Assert.Throws<InvalidOperationException>(() => c.VerifyPeerConfirmation(new byte[32]));
    }

    // RFC 9382 Appendix B, first vector: SPAKE2-P256-SHA256-HKDF-HMAC,
    // A='server', B='client', AAD empty. Values copied verbatim from
    // https://www.rfc-editor.org/rfc/rfc9382.txt (line breaks removed).
    private static class RfcVector
    {
        public const string M = "02886e2f97ace46e55ba9dd7242579f2993b64e16ef3dcab95afd497333d8fa12f";
        public const string W = "2ee57912099d31560b3a44b1184b9b4866e904c49d12ac5042c97dca461b1a5f";
        public const string X = "43dd0fd7215bdcb482879fca3220c6a968e66d70b1356cac18bb26c84a78d729";
        public const string PA = "04a56fa807caaa53a4d28dbb9853b9815c61a411118a6fe516a8798434751470"
                               + "f9010153ac33d0d5f2047ffdb1a3e42c9b4e6be662766e1eeb4116988ede5f912c";
        public const string Y = "dcb60106f276b02606d8ef0a328c02e4b629f84f89786af5befb0bc75b6e66be";
        public const string PB = "0406557e482bd03097ad0cbaa5df82115460d951e3451962f1eaf4367a420676"
                               + "d09857ccbc522686c83d1852abfa8ed6e4a1155cf8f1543ceca528afb591a1e0b7";
        public const string Ke = "0e0672dc86f8e45565d338b0540abe69";
        public const string AConf = "58ad4aa88e0b60d5061eb6b5dd93e80d9c4f00d127c65b3b35b1b5281fee38f0";
        public const string BConf = "d3e2e547f1ae04f2dbdbf0fc4b79f8ecff2dff314b5d32fe9fcef2fb26dc459b";
        public static readonly byte[] IdA = "server"u8.ToArray();
        public static readonly byte[] IdB = "client"u8.ToArray();
    }

    private static Spake2 VectorParty(bool isA) => new(
        Convert.FromHexString(RfcVector.W),
        Convert.FromHexString(isA ? RfcVector.X : RfcVector.Y),
        isClient: isA, idA: RfcVector.IdA, idB: RfcVector.IdB, aad: Array.Empty<byte>());

    [Fact]
    public void Rfc9382_vector_start_messages_match()
    {
        Assert.Equal(Convert.FromHexString(RfcVector.PA), VectorParty(true).Start());
        Assert.Equal(Convert.FromHexString(RfcVector.PB), VectorParty(false).Start());
    }

    [Fact]
    public void Rfc9382_vector_key_schedule_and_confirmations_match()
    {
        var a = VectorParty(true);
        var b = VectorParty(false);
        var ra = a.Finish(Convert.FromHexString(RfcVector.PB));
        var rb = b.Finish(Convert.FromHexString(RfcVector.PA));

        Assert.Equal(Convert.FromHexString(RfcVector.Ke), a.Ke);
        Assert.Equal(Convert.FromHexString(RfcVector.Ke), b.Ke);
        Assert.Equal(Convert.FromHexString(RfcVector.AConf), ra.ConfirmationTag);
        Assert.Equal(Convert.FromHexString(RfcVector.BConf), rb.ConfirmationTag);
        Assert.True(a.VerifyPeerConfirmation(rb.ConfirmationTag));
        Assert.True(b.VerifyPeerConfirmation(ra.ConfirmationTag));
        Assert.Equal(ra.Key, rb.Key);
    }
}
