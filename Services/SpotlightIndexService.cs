using System.Data;
using System.Diagnostics;
using System.IO;
using MacBar.Models;

namespace MacBar.Services;

public class SpotlightIndexService
{
    private readonly List<SpotlightItem> _indexedApps = [];
    private bool _isIndexed;

    public void BuildIndexAsync()
    {
        if (_isIndexed) return;
        _isIndexed = true;

        Task.Run(() =>
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var startMenuDirs = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu),
                Environment.GetFolderPath(Environment.SpecialFolder.StartMenu)
            };

            var found = new List<SpotlightItem>();

            foreach (string root in startMenuDirs)
            {
                if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;
                try
                {
                    foreach (string lnk in Directory.EnumerateFiles(root, "*.lnk", SearchOption.AllDirectories))
                    {
                        string name = Path.GetFileNameWithoutExtension(lnk);
                        if (string.IsNullOrWhiteSpace(name)) continue;
                        if (name.Contains("Uninstall", StringComparison.OrdinalIgnoreCase) ||
                            name.Contains("Desinstalar", StringComparison.OrdinalIgnoreCase))
                            continue;

                        if (!seen.Add(name)) continue;

                        found.Add(new SpotlightItem
                        {
                            Title = name,
                            Subtitle = "Aplicación · Menú Inicio",
                            Path = lnk,
                            Category = "Aplicación"
                        });
                    }
                }
                catch { }
            }

            found.Sort((a, b) => string.Compare(a.Title, b.Title, StringComparison.OrdinalIgnoreCase));

            lock (_indexedApps)
            {
                _indexedApps.Clear();
                _indexedApps.AddRange(found);
            }
        });
    }

    public List<SpotlightItem> Search(string query, Action openSettings, Action toggleTheme, Action toggleTaskbar)
    {
        var results = new List<SpotlightItem>();
        string q = query.Trim();
        if (string.IsNullOrEmpty(q)) return results;

        // 1. Quick math calculator (e.g. "24 * 12" or "=100/4")
        if (TryEvaluateMath(q, out string mathResult))
        {
            results.Add(new SpotlightItem
            {
                Title = $"= {mathResult}",
                Subtitle = $"Calculadora · Clic o Enter para copiar \"{mathResult}\"",
                Category = "Cálculo",
                CustomAction = () =>
                {
                    try { System.Windows.Clipboard.SetText(mathResult); } catch { }
                }
            });
        }

        // 2. Built-in WinFlow commands
        var builtIns = new (string Keywords, SpotlightItem Item)[]
        {
            ("configuracion winflow ajustes settings dock", new SpotlightItem
            {
                Title = "Configuración de WinFlow",
                Subtitle = "Ajustar Dock, tema, apps ancladas y barra de tareas",
                Category = "WinFlow",
                CustomAction = openSettings
            }),
            ("tema oscuro claro dark light modo", new SpotlightItem
            {
                Title = "Cambiar tema Claro / Oscuro",
                Subtitle = "Alterna el estilo visual de WinFlow al instante",
                Category = "WinFlow",
                CustomAction = toggleTheme
            }),
            ("barra windows taskbar windhawk mostrar ocultar", new SpotlightItem
            {
                Title = "Mostrar / Ocultar barra de Windows",
                Subtitle = "Atajo global: Ctrl + Alt + T",
                Category = "WinFlow",
                CustomAction = toggleTaskbar
            }),
            ("captura pantalla screenshot recorte", new SpotlightItem
            {
                Title = "Captura de pantalla",
                Subtitle = "Abrir herramienta de recorte de Windows",
                Category = "Sistema",
                CustomAction = Native.Win32.TriggerShortcutWinShiftS
            }),
            ("administrador tareas task manager procesos", new SpotlightItem
            {
                Title = "Administrador de tareas",
                Subtitle = "Abrir taskmgr.exe",
                Category = "Sistema",
                Path = "taskmgr.exe"
            }),
            ("configuracion windows sistema settings", new SpotlightItem
            {
                Title = "Configuración de Windows",
                Subtitle = "Abrir ms-settings:",
                Category = "Sistema",
                Path = "ms-settings:"
            })
        };

        foreach (var (kw, item) in builtIns)
        {
            if (kw.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                item.Title.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                results.Add(item);
            }
        }

        // 3. Indexed Start Menu applications
        List<SpotlightItem> appMatches;
        lock (_indexedApps)
        {
            appMatches = _indexedApps
                .Where(a => a.Title.Contains(q, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(a => a.Title.StartsWith(q, StringComparison.OrdinalIgnoreCase))
                .ThenBy(a => a.Title.Length)
                .Take(8)
                .ToList();
        }

        foreach (var app in appMatches)
        {
            app.Icon ??= IconHelper.GetIconForPath(app.Path);
            results.Add(app);
        }

        // 4. Web search fallback if URL or query
        if (q.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            q.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            results.Add(new SpotlightItem
            {
                Title = $"Abrir {q}",
                Subtitle = "Abrir enlace en el navegador predeterminado",
                Category = "Web",
                Path = q
            });
        }
        else if (results.Count < 4)
        {
            string url = $"https://www.google.com/search?q={Uri.EscapeDataString(q)}";
            results.Add(new SpotlightItem
            {
                Title = $"Buscar \"{q}\" en Google",
                Subtitle = "Abrir búsqueda en el navegador",
                Category = "Web",
                Path = url
            });
        }

        return results.Take(9).ToList();
    }

    public static void Execute(SpotlightItem item)
    {
        if (item.CustomAction is not null)
        {
            item.CustomAction();
            return;
        }

        if (!string.IsNullOrWhiteSpace(item.Path))
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = item.Path,
                    UseShellExecute = true
                });
            }
            catch { }
        }
    }

    private static bool TryEvaluateMath(string input, out string result)
    {
        result = "";
        string expr = input.StartsWith('=') ? input[1..].Trim() : input;
        if (expr.Length < 3) return false;
        if (!expr.Any(c => c is '+' or '-' or '*' or '/' or '%')) return false;
        if (!expr.All(c => char.IsDigit(c) || c is '+' or '-' or '*' or '/' or '%' or '.' or '(' or ')' or ' '))
            return false;

        try
        {
            using var dt = new DataTable();
            object? val = dt.Compute(expr, null);
            if (val is not null && val != DBNull.Value)
            {
                double num = Convert.ToDouble(val);
                if (!double.IsNaN(num) && !double.IsInfinity(num))
                {
                    result = Math.Abs(num % 1) < 1e-9
                        ? ((long)Math.Round(num)).ToString()
                        : num.ToString("0.####");
                    return true;
                }
            }
        }
        catch { }

        return false;
    }
}
