using Microsoft.Data.Sqlite;
using System;
using System.IO;

namespace SysBot.Pokemon.WebAPI.Data;

// Single-file SQLite store for accounts, sessions, and trade history, kept
// next to the bot binary — matches this project's existing "flat file in
// AppContext.BaseDirectory" convention (see member-keys.txt, pokemon-catalog).
public static class AppDb
{
    private static readonly string DbPath = Path.Combine(AppContext.BaseDirectory, "bonesbot-app.db");
    private static readonly string ConnectionString = $"Data Source={DbPath}";

    public static void Initialize()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS Users (
                Id TEXT PRIMARY KEY,
                Provider TEXT NOT NULL,
                ProviderSubject TEXT NOT NULL,
                Email TEXT NULL,
                DisplayName TEXT NULL,
                CreatedAtUtc TEXT NOT NULL,
                LastSeenAtUtc TEXT NOT NULL,
                UNIQUE(Provider, ProviderSubject)
            );

            CREATE TABLE IF NOT EXISTS Sessions (
                Token TEXT PRIMARY KEY,
                UserId TEXT NOT NULL REFERENCES Users(Id),
                CreatedAtUtc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS TradeHistory (
                Id TEXT PRIMARY KEY,
                UserId TEXT NOT NULL REFERENCES Users(Id),
                SpeciesName TEXT NOT NULL,
                IsShiny INTEGER NOT NULL,
                Level INTEGER NOT NULL,
                TradeCode INTEGER NOT NULL,
                RequestedAtUtc TEXT NOT NULL,
                CompletedAtUtc TEXT NULL,
                FilePath TEXT NULL
            );

            CREATE INDEX IF NOT EXISTS IX_Sessions_UserId ON Sessions(UserId);
            CREATE INDEX IF NOT EXISTS IX_TradeHistory_UserId ON TradeHistory(UserId);
            """;
        cmd.ExecuteNonQuery();
    }

    public static SqliteConnection OpenConnection()
    {
        var conn = new SqliteConnection(ConnectionString);
        conn.Open();
        return conn;
    }
}
