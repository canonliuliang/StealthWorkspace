-- Owner-only, read-only snapshot. Run manually in D1 Studio on the account database.
-- No mailbox, device, IP, credential, verifier, ciphertext or object name is returned.
-- NULL means no global counter has been recorded. This is not a delivery receipt.
SELECT
  date('now') AS utc_day,
  (SELECT COUNT(*) FROM users) AS registered_accounts,
  (SELECT COUNT(*) FROM accounts) AS verified_accounts,
  (SELECT COUNT(*) FROM accounts WHERE bound = 1) AS bound_vaults,
  (SELECT COUNT(*) FROM sessions WHERE expires_at > unixepoch()) AS unexpired_sessions,
  (SELECT COUNT(*) FROM users WHERE locked_until > unixepoch()) AS locked_vault_checks,
  (SELECT COUNT(*) FROM email_challenges WHERE delivered = 1 AND attempts < 5 AND expires > unixepoch()) AS usable_codes,
  (SELECT CASE WHEN window = unixepoch('now','start of day') THEN used ELSE 0 END
     FROM send_limits WHERE scope = 'account-mail-day') AS send_attempts_today;
