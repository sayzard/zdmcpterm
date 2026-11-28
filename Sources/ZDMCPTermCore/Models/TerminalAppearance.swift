import Foundation

public struct TerminalAppearance: Codable, Sendable, Equatable {
    public var themeName: String
    public var fontFamily: String
    public var fontSize: Double
    public var backgroundOpacity: Double
    public var language: AppLanguage

    public init(
        themeName: String = "Catppuccin Mocha",
        fontFamily: String = "SF Mono",
        fontSize: Double = 13.0,
        backgroundOpacity: Double = 1.0,
        language: AppLanguage = .system
    ) {
        self.themeName = themeName
        self.fontFamily = fontFamily
        self.fontSize = fontSize
        self.backgroundOpacity = backgroundOpacity
        self.language = language
    }

    private enum CodingKeys: String, CodingKey {
        case themeName
        case fontFamily
        case fontSize
        case backgroundOpacity
        case language
    }

    public init(from decoder: any Decoder) throws {
        let container = try decoder.container(keyedBy: CodingKeys.self)
        self.themeName = try container.decodeIfPresent(String.self, forKey: .themeName) ?? "Catppuccin Mocha"
        self.fontFamily = try container.decodeIfPresent(String.self, forKey: .fontFamily) ?? "SF Mono"
        self.fontSize = try container.decodeIfPresent(Double.self, forKey: .fontSize) ?? 13.0
        self.backgroundOpacity = try container.decodeIfPresent(Double.self, forKey: .backgroundOpacity) ?? 1.0
        self.language = try container.decodeIfPresent(AppLanguage.self, forKey: .language) ?? .system
    }
}
