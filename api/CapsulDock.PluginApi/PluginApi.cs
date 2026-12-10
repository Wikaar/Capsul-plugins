using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;

namespace CapsulDock.Plugins;

/// <summary>
/// Плагин Capsul Dock. Док находит в DLL плагина все открытые классы с этим интерфейсом и конструктором без параметров,
/// создаёт их и вызывает <see cref="Start"/>. Всё, что плагин добавляет (команды, виджеты, инструменты мозга),
/// он регистрирует через <see cref="IPluginHost"/> в Start.
/// </summary>
public interface ICapsulPlugin
{
    /// <summary>Постоянный идентификатор, латиницей: «weather-alerts». По нему плагин включают и выключают.</summary>
    string Id { get; }

    /// <summary>Название для настроек: «Предупреждения о погоде».</summary>
    string Name { get; }

    /// <summary>Что умеет — одной-двумя фразами.</summary>
    string Description { get; }

    /// <summary>Док запускает плагин (в потоке окна — можно сразу создавать элементы WPF).</summary>
    void Start(IPluginHost host);

    /// <summary>Док закрывается или плагин выключили — освободить ресурсы, остановить таймеры.</summary>
    void Stop();
}

/// <summary>Что сказали помощнику: вся фраза и то, что после шаблона «*».</summary>
public sealed class PluginCommandContext
{
    public PluginCommandContext(string phrase, string text)
    {
        Phrase = phrase;
        Text = text;
    }

    /// <summary>Вся фраза в нижнем регистре, без имени помощника и знаков препинания: «найди рецепт борща».</summary>
    public string Phrase { get; }

    /// <summary>Слова после шаблона со «*» («найди рецепт *» → «борща»); для точной фразы — пусто.</summary>
    public string Text { get; }
}

/// <summary>Возможности Дока для плагина.</summary>
public interface IPluginHost
{
    /// <summary>Версия Capsul Dock («0.30.0»).</summary>
    string DockVersion { get; }

    /// <summary>Как сейчас зовут помощника («Капсулка» или своё имя).</summary>
    string AssistantName { get; }

    /// <summary>Своя папка плагина для настроек и данных (%AppData%\CapsulDock\plugins-data\&lt;Id&gt;).</summary>
    string DataFolder { get; }

    /// <summary>
    /// Голосовая (и текстовая — из чата) команда. Фразы — как их говорят: «какой курс биткоина»;
    /// «*» в конце — дальше любые слова («найди рецепт *»). Обработчик возвращает, что ответить голосом,
    /// пустую строку — короткое «Есть, сэр», null — «это не моё», и фраза пойдёт дальше (быстрым командам и мозгу).
    /// </summary>
    void AddCommand(string[] phrases, Func<PluginCommandContext, Task<string?>> handler, string? description = null);

    /// <summary>
    /// Виджет для рабочего стола и Капс-экрана («Добавить виджет»). kind — латиницей, уникально внутри плагина.
    /// create вызывается для каждой копии виджета в потоке окна.
    /// </summary>
    void AddWidget(string kind, string title, Func<FrameworkElement> create);

    /// <summary>
    /// Инструмент для мозга помощника (Groq, Gemini, Claude, ChatGPT): мозг сам решает, когда его вызвать.
    /// name — латиницей («crypto_price»), parameters — имя параметра → описание (все строковые, все обязательные).
    /// Результат — короткий текст, который мозг перескажет.
    /// </summary>
    void AddBrainTool(string name, string description, IReadOnlyDictionary<string, string> parameters,
        Func<IReadOnlyDictionary<string, string>, Task<string>> run);

    /// <summary>Сказать голосом помощника.</summary>
    Task SayAsync(string text);

    /// <summary>Карточка уведомления над глазами дока.</summary>
    void Notify(string title, string text);

    /// <summary>Спросить мозг помощника (тот, что выбран в настройках) и получить ответ текстом.</summary>
    Task<string> AskBrainAsync(string prompt);

    /// <summary>Строка в журнал Дока (с именем плагина).</summary>
    void Log(string message);
}
