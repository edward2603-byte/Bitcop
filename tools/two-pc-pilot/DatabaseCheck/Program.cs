using Microsoft.Data.Sqlite;
using System.Text;

Console.OutputEncoding = Encoding.UTF8;
var database = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WorkControl", "Pilot2PC", "data", "pilot.db");
if (!File.Exists(database)) { Console.Error.WriteLine("Тестовая база не найдена."); return 1; }
try
{
    using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Mode = SqliteOpenMode.ReadOnly }.ToString());
    connection.Open();
    foreach (var item in new[] { ("Сотрудников", "Employees"), ("Пользователей", "AppUsers"), ("Ролей", "AppRoles") })
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM \"{item.Item2}\"";
        Console.WriteLine($"{item.Item1}: {command.ExecuteScalar()}");
    }
    return 0;
}
catch (SqliteException)
{
    Console.Error.WriteLine("Не удалось прочитать тестовую базу; состояние не изменено.");
    return 1;
}
