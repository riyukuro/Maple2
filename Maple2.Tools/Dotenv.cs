using System;
using System.IO;

namespace Maple2.Tools;

public static class DotEnv {
    public static void Load() {
        Load(Path.Combine(Paths.SOLUTION_DIR, ".env"));
    }

    // Sets every KEY=value line of the file as an environment variable, over the value already set.
    public static void Load(string dotenv) {
        if (!File.Exists(dotenv)) {
            Console.WriteLine($"No .env file found at path: {dotenv}");
            return;
        }

        int number = 0;
        foreach (string line in File.ReadAllLines(dotenv)) {
            number++;
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith("#")) {
                continue;
            }

            int index = line.IndexOf('=');
            if (index == -1) {
                // Not the line itself: a password on a line of its own would be in the log.
                Console.WriteLine($"Line {number} of .env has no '=' and is left out.");
                continue;
            }

            string key = line[..index].Trim();
            Environment.SetEnvironmentVariable(key, Value(line[(index + 1)..]));
        }
    }

    // The value without the spaces around it and without one pair of quotes ('...' or "..."), as docker compose reads the
    // same file. Between the quotes nothing is changed: a password that starts or ends with a space or a quote is written
    // in quotes.
    private static string Value(string text) {
        string value = text.Trim();
        return value.Length >= 2 && (value[0] is '\'' or '"') && value[^1] == value[0] ? value[1..^1] : value;
    }
}
