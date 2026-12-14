# BlueMail.Smime

S/MIME signing, verification, encryption and decryption. CMS from `System.Security.Cryptography.Pkcs` (dotnet/runtime, the one
exception to BCL-only cryptography, docs/00 D44); AuthEnvelopedData (AES-GCM) written here on `System.Formats.Asn1` and `AesGcm`.
The class is `SmimeCms` (a class named `Smime` would be hidden by the namespace).

| Standard | Done | Not done |
|---|---|---|
| RFC 8551 (S/MIME 4.0 messages) | clear-signed (multipart/signed, application/pkcs7-signature, micalg=sha-256), opaque signed and enveloped (application/pkcs7-mime signed-data, enveloped-data, authEnveloped-data, also x-pkcs7 and .p7m octet-stream), nested layers (sign then encrypt), canonical CRLF before signing, SMIMECapabilities (AES-256-GCM, AES-256-CBC, AES-128-CBC) | compressed-data (RFC 3274), certs-only messages, triple wrapping, signed receipts (RFC 2634) |
| RFC 8550 (certificates) | chain to a trusted root at the signing time, emailProtection usage, signer address from subjectAltName rfc822Name or the subject's emailAddress, revocation through a caller callback | — |
| RFC 6960 (OCSP), RFC 5280 5 (CRL) | `RevocationChecker`: OCSP (SHA-1 CertID, POST) from the AIA URLs first, then CRLs from the distribution points; answers signed by the issuer or a delegated responder (id-kp-OCSPSigning), RSA or ECDSA; stale answers ignored; fetching is the caller's (BlueMail: SafeHttpFetcher) | OCSP nonces, delta and indirect CRLs |
| RFC 5652 (CMS) | SignedData (SHA-256, signing time, issuer and serial; RSA or ECDSA signers) via the Pkcs package; EnvelopedData (AES-CBC) via the package for RSA-only mail and `Enveloped` (written here) when a recipient has an EC key, `Enveloped` read first for AES-CBC with any recipient | — |
| RFC 5753 / RFC 8551 2.7 (ECDH key agreement) | `Recipients`: ephemeral-static ECDH, ANSI X9.63 KDF, AES key wrap (RFC 3394, `AesKeyWrap`); written P-256 + SHA-256 + AES-128 wrap, P-384 + SHA-384 + AES-256 wrap, P-521 + SHA-512 + AES-256 wrap; read standard and cofactor ECDH with SHA-1/224/256/384/512 KDFs, AES-128/192/256 wrap, recipients by issuer and serial or rKeyId; in EnvelopedData and AuthEnvelopedData | static originator keys (no S/MIME client writes them), X25519/X448 (RFC 8418; not in the BCL) |
| RFC 5083 / 5084 (AuthEnvelopedData, AES-GCM) | writing AES-256-GCM with RSA PKCS#1 v1.5 key transport or ECDH key agreement; reading AES-128/192/256-GCM, RSA PKCS#1 v1.5 and OAEP (SHA-1/SHA-256), recipients by issuer and serial or subject key identifier, authenticated attributes | — |

Raw MIME: `MimeEntity` splits headers and multipart bodies on bytes (a signature covers bytes; RFC 2046 5.1.1, the CRLF before a
delimiter belongs to the delimiter), and decodes base64 and quoted-printable.

Verification: `SmimeTests` (unit) and `SmimeInteropTests` (OpenSSL 3 `smime`/`cms` in the tools container, both directions:
clear-signed, opaque-signed, CMS-signed, AES-CBC, AES-GCM with PKCS#1 and OAEP, signed then encrypted, EC recipients (P-256/P-384, SHA-1/256/384/512 KDFs, cofactor mode, rKeyId, CBC and GCM) and ECDSA signers; `openssl ocsp` answering our
OCSP requests as a delegated responder and as the issuer), `RevocationTests` (CRLs built by .NET's CertificateRevocationListBuilder).
