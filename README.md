# biorand-common
Common .NET library for BioRand projects.

## Running a generator agent

A generator agent signs in to the BioRand API as an app, with the client ID and a client secret of that app.
The app needs the `generator` permission for the game.

```csharp
var agent = new RandomizerAgent("https://api.example.com", clientId, clientSecret, gameId, handler);
await agent.RunAsync(cancellationToken);
```

Generators built on `IntelOrca.Biohazard.BioRand.REE` have an `agent` command that does this:

```
export BIORAND_CLIENT_ID=<client id>
export BIORAND_CLIENT_SECRET=<client secret>
<generator> agent https://api.example.com -i input.pak
```

`--client-id` and `--client-secret` can be used instead and win over the environment variables,
but other users of the machine may be able to see a secret given on the command line.

Use the `https://` address of the API directly. The credentials are not sent again when the server
redirects a request, for example from `http://` to `https://`.
