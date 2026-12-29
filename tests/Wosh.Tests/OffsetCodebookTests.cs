using Org.BouncyCastle.Crypto.Engines;
using Org.BouncyCastle.Crypto.Modes;
using Org.BouncyCastle.Crypto.Parameters;
using Wosh.Protocol;
using Xunit;

namespace Wosh.Tests;

public class OffsetCodebookTests
{
    [Theory]
    // RFC 7253, appendix A: its samples without associated data.
    [InlineData("BBAA99887766554433221100", "", "785407BFFFC8AD9EDCC5520AC9111EE6")]
    [InlineData("BBAA99887766554433221103", "0001020304050607", "45DD69F8F5AAE72414054CD1F35D82760B2CD00D2F99BFA9")]
    public void The_standards_own_examples(string nonce, string plain, string expected)
    {
        var cipher = new OffsetCodebook(Convert.FromHexString("000102030405060708090A0B0C0D0E0F"));
        var text = Convert.FromHexString(plain);
        var output = new byte[text.Length + OffsetCodebook.TagBytes];

        cipher.Seal(Convert.FromHexString(nonce), text, output);

        Assert.Equal(expected, Convert.ToHexString(output));
    }

    [Fact]
    public void Every_length_and_nonce_gives_what_Bouncy_Castles_own_mode_gives()
    {
        const int seed = 7253, longest = 1500, rounds = 2;
        var random = new Random(seed);
        var key = new byte[OffsetCodebook.KeyBytes];
        random.NextBytes(key);
        var cipher = new OffsetCodebook(key);
        for (var length = 0; length <= longest * rounds; length++)
        {
            var plain = new byte[length % (longest + 1)];
            var nonce = new byte[OffsetCodebook.NonceBytes];
            random.NextBytes(plain);
            random.NextBytes(nonce);
            var output = new byte[plain.Length + OffsetCodebook.TagBytes];
            cipher.Seal(nonce, plain, output);
            Assert.Equal(SealedByBouncyCastle(key, nonce, plain), output);

            var opened = new byte[plain.Length];
            Assert.True(cipher.TryOpen(nonce, output, opened));
            Assert.Equal(plain, opened);
        }
    }

    [Fact]
    public void Nothing_is_left_of_a_text_that_was_changed()
    {
        const int length = 40;
        var plain = new byte[length];
        plain.AsSpan().Fill(1);
        var nonce = new byte[OffsetCodebook.NonceBytes];
        var cipher = new OffsetCodebook(PacketSeal.NewKey());
        var output = new byte[length + OffsetCodebook.TagBytes];
        cipher.Seal(nonce, plain, output);
        for (var i = 0; i < output.Length; i++)
        {
            output[i] ^= 1;
            var opened = new byte[length];
            Assert.False(cipher.TryOpen(nonce, output, opened));
            Assert.Equal(new byte[length], opened);
            output[i] ^= 1;
        }
    }

    private static byte[] SealedByBouncyCastle(byte[] key, byte[] nonce, byte[] plain)
    {
        const int tagBits = 8 * OffsetCodebook.TagBytes;
        var cipher = new OcbBlockCipher(new AesEngine(), new AesEngine());
        cipher.Init(true, new AeadParameters(new KeyParameter(key), tagBits, nonce));
        var output = new byte[cipher.GetOutputSize(plain.Length)];
        var written = cipher.ProcessBytes(plain, 0, plain.Length, output, 0);
        cipher.DoFinal(output, written);
        return output;
    }
}
