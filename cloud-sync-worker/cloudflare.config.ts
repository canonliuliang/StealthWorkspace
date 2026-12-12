// Stealth Cloud Sync Worker configuration (Cloudflare cf CLI)
export default {
  name: "stealth-cloud-sync",
  main: "worker.js",
  compatibility_date: "2026-12-05",
  compatibility_flags: ["fetch_redirect_error"],
  observability: {
    enabled: true,
    traces: {
      enabled: true,
    },
  },
};
