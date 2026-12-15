# Voluntary support

All GameTune features are free. Support is voluntary and does not unlock anything.

The "Support the author" page lists the methods configured in [`src/GameTune.App/SupportLinks.cs`](../src/GameTune.App/SupportLinks.cs):

- **Diaka** (bank card) — opens the author's page in the browser.
- **PayPal** — copies the author's e-mail and opens PayPal "Send". Ukrainian PayPal accounts can only receive "Friends and family" transfers by e-mail; PayPal.me links and donation pages are not available for them.
- **Crypto** — TRON (USDT/TRX, TRC-20), Ethereum (ETH/USDT, ERC-20), Bitcoin and Litecoin. Each card shows a QR code generated from the address, the address itself and a copy button; after copying, the app warns to send only on that network. The addresses were checked against their network checksums (Base58Check, EIP-55, Bech32) and the QR images were verified by decoding them back.

Rules:

- GameTune never handles payments, card data or credentials. Only `https` links are opened, in the external browser.
- A method without a link or address is hidden. Placeholder destinations are never shown.
- Forks must replace these destinations with their own or remove them.
