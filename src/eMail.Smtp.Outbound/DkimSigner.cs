using System.Security.Cryptography;
using MimeKit;
using MimeKit.Cryptography;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.OpenSsl;

namespace eMail.Smtp.Outbound;

public static class DkimSigningHelper
{
    public static void SignMessage(MimeMessage message, string domain, string selector, string privateKeyPem)
    {
        var signer = CreateSigner(privateKeyPem, domain, selector);
        signer.HeaderCanonicalizationAlgorithm = DkimCanonicalizationAlgorithm.Relaxed;
        signer.BodyCanonicalizationAlgorithm = DkimCanonicalizationAlgorithm.Relaxed;
        var headers = new HeaderId[]
        {
            HeaderId.From,
            HeaderId.To,
            HeaderId.Subject,
            HeaderId.Date,
            HeaderId.MessageId,
            HeaderId.MimeVersion,
            HeaderId.ContentType
        };
        signer.Sign(message, headers);
    }

    public static (string privateKey, string publicKey) GenerateKeyPair()
    {
        using var rsa = RSA.Create(2048);

        var privateKey = rsa.ExportRSAPrivateKeyPem();
        var publicKeyBytes = rsa.ExportSubjectPublicKeyInfo();
        var publicKeyBase64 = Convert.ToBase64String(publicKeyBytes);

        return (privateKey, publicKeyBase64);
    }

    private static DkimSigner CreateSigner(string privateKeyPem, string domain, string selector)
    {
        using var reader = new StringReader(privateKeyPem);
        var pemReader = new PemReader(reader);
        var keyObject = pemReader.ReadObject();

        AsymmetricKeyParameter key;
        if (keyObject is AsymmetricCipherKeyPair keyPair)
            key = keyPair.Private;
        else if (keyObject is AsymmetricKeyParameter akp)
            key = akp;
        else
            throw new InvalidOperationException("Could not read private key");

        return new DkimSigner(key, domain, selector);
    }
}
