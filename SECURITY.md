# Security

inventor-mcp runs on your PC with your user account's permissions and drives your Inventor session. Keep that in mind when you decide which client and settings to use.

- **Code execution is off by default.** With it on, the model can run any Python or iLogic code on your PC and save iLogic rules and event triggers into your files, where they run for anyone who opens them. Only turn it on if you'll read each script before approving it, and be careful when the model has been reading content you didn't write (part names, iProperties, rules from other people's files). That content could try to steer it.
- **Keep the HTTP transport local.** `--http` binds to `127.0.0.1` and has no authentication. Don't forward, tunnel or expose the port.
- **Paths aren't restricted.** Save, export and open tools accept any path your account can reach.

## Reporting a vulnerability

Please use GitHub's private vulnerability reporting (**Security** tab → **Report a vulnerability**) rather than a public issue.
