using System;
using System.Data.SQLite;
using System.Globalization;
using System.IO;
using System.Text;

namespace NavigationShurely.LegacyBibleReader
{
    internal static class Program
    {
        private const string StreamHeader = "NAVIGATIONSHURELY-LEGACY-BIBLE-1";

        // This provider is the exact .NET Framework 4.0 mixed-mode provider
        // used by the source application. Keep the key inside this isolated
        // reader process and never send it to the parent app or terminal.
        private const string DatabaseKey = "4ngd4t1ngd55n!";

        private static int Main(string[] args)
        {
            Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

            try
            {
                if (args.Length != 1)
                    throw new ArgumentException("Expected exactly one encrypted Bible database path.");

                string path = Path.GetFullPath(args[0]);
                if (!File.Exists(path))
                    throw new FileNotFoundException("The source Bible database was not found.", path);

                var builder = new SQLiteConnectionStringBuilder
                {
                    DataSource = path,
                    Version = 3,
                    Password = DatabaseKey,
                    ReadOnly = true
                };

                using (var connection = new SQLiteConnection(builder.ConnectionString))
                {
                    connection.Open();

                    using (var command = connection.CreateCommand())
                    {
                        command.CommandText = "SELECT `bcv`, `content` FROM `bible` ORDER BY `index`;";
                        using (SQLiteDataReader reader = command.ExecuteReader())
                        {
                            // The header is emitted only after the provider has
                            // successfully unlocked the database and prepared
                            // the expected query.
                            Console.WriteLine(StreamHeader);

                            while (reader.Read())
                            {
                                long reference = reader.GetInt64(0);
                                int bookId = (int)(reference / 1_000_000L) - 100;
                                int chapter = (int)((reference / 1_000L) % 1_000L);
                                int verse = (int)(reference % 1_000L);
                                string text = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);

                                if (bookId < 1 || bookId > 66 ||
                                    chapter < 1 || chapter > 999 ||
                                    verse < 1 || verse > 999 ||
                                    string.IsNullOrWhiteSpace(text))
                                {
                                    continue;
                                }

                                string encodedText = Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
                                Console.Write(bookId.ToString(CultureInfo.InvariantCulture));
                                Console.Write('\t');
                                Console.Write(chapter.ToString(CultureInfo.InvariantCulture));
                                Console.Write('\t');
                                Console.Write(verse.ToString(CultureInfo.InvariantCulture));
                                Console.Write('\t');
                                Console.WriteLine(encodedText);
                            }
                        }
                    }
                }

                return 0;
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine(exception.GetType().Name + ": " + exception.Message);
                return 2;
            }
        }
    }
}
