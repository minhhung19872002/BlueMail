// Prints the base64 SHA-256 SPKI pins of every certificate the BlueID dev (id.blue.test:54443 on this machine) serves, comma
// separated, for Chrome's --ignore-certificate-errors-spki-list: the browser then trusts exactly those certificates and checks
// every other one as usual. Run synchronously by playwright.config.ts; prints nothing when the BlueID dev is not reachable.
const tls = require("node:tls");
const crypto = require("node:crypto");

const socket = tls.connect({ host: "127.0.0.1", port: 54443, servername: "id.blue.test", rejectUnauthorized: false }, () => {
  const pins = [];
  const seen = new Set();
  for (let cert = socket.getPeerCertificate(true); cert && !seen.has(cert.fingerprint256); cert = cert.issuerCertificate) {
    seen.add(cert.fingerprint256);
    const spki = new crypto.X509Certificate(cert.raw).publicKey.export({ type: "spki", format: "der" });
    pins.push(crypto.createHash("sha256").update(spki).digest("base64"));
  }
  process.stdout.write(pins.join(","));
  socket.end();
});
socket.setTimeout(5000, () => socket.destroy());
socket.on("error", () => process.exit(0));
