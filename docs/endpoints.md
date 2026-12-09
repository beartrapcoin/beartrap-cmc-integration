# Implemented endpoints and safe operation

CMC base address: `https://pro-api.coinmarketcap.com/`.
The server-side `X-CMC_PRO_API_KEY` header is redacted by HTTP client registration.
Redirects and cookies are disabled.

| Feature | Method and path | Notes |
|---|---|---|
| Key information | GET `/v1/key/info` | Explicit operation; not called automatically by registration |
| New tokens | POST `/v1/dex/new/list` | BNB platform ID `14`, validated filters and cursor |
| Trending | POST `/v1/dex/tokens/trending/list` | `boostType=all` |
| Boosted | POST `/v1/dex/tokens/trending/list` | `boostType=onlyBoost` |
| Token detail / activity | GET `/v1/dex/token` | `platform=bsc`, matching token address |
| Transaction evidence | GET `/v1/dex/tokens/transactions` | Bounded pagination, repeated-cursor detection |
| Holder evidence | POST `/v1/dex/holders/list` | BNB address, `tag_all`, locally bounded evidence |

Discovery cache keys include credentials and effective upstream query filters.
Configuration changes cannot return a response under a different credential.
Local filtering reuses cached data. Market Activity reuses discovery evidence
when all required intervals are present before requesting token detail.

Manual Buying Momentum reads only the first New and Trending pages, at most
100 entries each, and makes at most two CMC requests. It does not scan Boosted
separately, paginate, run new risk analysis or automatically send messages.
Automatic scans reuse this qualification pipeline, cap host analyses at three
candidates, and retain scheduling/cooldown/budget guards.

Default qualification:

- Market cap: USD 10,000 through USD 1,000,000.
- Five-minute volume: at least USD 2,000; buyers: at least 10.
- Buy pressure: at least 65%.
- Five-minute price change: 3% through 30%.
- Any nonempty source label, including unfamiliar sources, is accepted.

These are heuristics, not CMC recommendations. Missing required metrics remain
unavailable; negative/invalid data and ambiguous statistics are not repaired.

Telegram uses `https://api.telegram.org/` and `sendPhoto`. Only the consuming host
can authorize sending. Host image generation may have external costs; none is
implemented here. HTTP request logging for this client is disabled because its
URL contains the bot credential; hosts must also redact it in custom tracing.

Default example configuration disables all network-producing features. None of
the documented endpoints was contacted to validate this extraction.
