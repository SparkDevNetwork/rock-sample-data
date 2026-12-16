# Rock Sample Data loader CLI

Loads [Rock Sample Data](https://github.com/SparkDevNetwork/rock-sample-data) into a new Rock database from a command line or a script. It is for demo, training, and test sites. It refuses a database that already has people.

You need Windows, the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0), and a fresh Rock install that nobody has been added to. Run this on the web server:

```
dnx SparkDevNetwork.Rock.SampleData.Cli --yes --prerelease --dataset full-7 --site "C:\inetpub\wwwroot" --login-password "PickOne"
```

`dnx` comes with the .NET 10 SDK. It gets the newest version of this tool from nuget.org and runs it. `--yes` and `--prerelease` are `dnx`'s own options. The rest are this tool's:

| Option | Meaning |
|---|---|
| `--dataset` | `core-1`, `core-3`, or `full-7`. Downloads the newest package of it that Spark hosts for your Rock, checks Spark's signature and the package's checksum, and loads it the way Rock's own installer does. |
| `--site` | The folder of your Rock site. The Rock version, keys, and connection string come from there. |
| `--login-password` | Loads sample logins, all with this password. Use a strong one on any site other people can reach. Leave it out to load none. |
| `--stable-only` | Uses only stable releases. Without it, the newest release wins, prerelease or not. |

It exits with 0 only when the data loaded. Otherwise it prints one line that says why, and nothing is loaded.

Stop the Rock site before you run it, and start it again after. [Keep a demo or test site fresh](https://github.com/SparkDevNetwork/rock-sample-data/blob/main/docs/demo-sites.md) has the whole routine, with a sample script. The [loader README](https://github.com/SparkDevNetwork/rock-sample-data/blob/main/loader/README.md#loading-a-package) has every option.
