import Foundation

/// Display-only resolver that translates cryptic OEM factory/regulatory phone model codes
/// (e.g., `CPH2371`, `SM-A546E`, `2201116SG`, `RMX3851`) into human-readable labels without
/// altering protocol names, SPKI fingerprints, or trust matching keys.
public enum FriendlyDeviceNameResolver {
    private static let exactModelNames: [String: String] = [
        "CPH2371": "OPPO Reno7 5G"
    ]

    private static let prefixModelNames: [(prefix: String, friendlyName: String)] = [
        ("SM-S938", "Samsung Galaxy S25 Ultra"),
        ("SM-S936", "Samsung Galaxy S25+"),
        ("SM-S931", "Samsung Galaxy S25"),
        ("SM-S928", "Samsung Galaxy S24 Ultra"),
        ("SM-S926", "Samsung Galaxy S24+"),
        ("SM-S921", "Samsung Galaxy S24"),
        ("SM-S918", "Samsung Galaxy S23 Ultra"),
        ("SM-S916", "Samsung Galaxy S23+"),
        ("SM-S911", "Samsung Galaxy S23"),
        ("SM-A556", "Samsung Galaxy A55"),
        ("SM-A546", "Samsung Galaxy A54"),
        ("SM-A356", "Samsung Galaxy A35"),
        ("SM-A155", "Samsung Galaxy A15"),
        ("SM-A156", "Samsung Galaxy A15"),
        ("SM-A135", "Samsung Galaxy A13"),
        ("SM-A136", "Samsung Galaxy A13"),
        ("SM-J7", "Samsung Galaxy J7")
    ]

    private static let oppoRegex = try! NSRegularExpression(pattern: "^CPH\\d{4}[A-Z0-9]*$", options: [.caseInsensitive])
    private static let realmeRegex = try! NSRegularExpression(pattern: "^RMX\\d{4}[A-Z0-9]*$", options: [.caseInsensitive])
    private static let samsungRegex = try! NSRegularExpression(pattern: "^SM-[A-Z]\\d{3}[A-Z0-9]*$", options: [.caseInsensitive])
    private static let xiaomiRegex = try! NSRegularExpression(pattern: "^(\\d{6,8}[A-Z0-9]{1,3}|M\\d{4}[A-Z]\\d+[A-Z]*)$", options: [.caseInsensitive])
    private static let vivoRegex = try! NSRegularExpression(pattern: "^V\\d{4}[A-Z]?$", options: [.caseInsensitive])
    private static let motorolaRegex = try! NSRegularExpression(pattern: "^XT\\d{4}-\\d+$", options: [.caseInsensitive])
    private static let sonyRegex = try! NSRegularExpression(pattern: "^XQ-[A-Z]{2}\\d{2}$", options: [.caseInsensitive])

    public static func formatDisplayName(_ rawName: String?) -> String {
        guard let trimmed = rawName?.trimmingCharacters(in: .whitespacesAndNewlines),
              !trimmed.isEmpty else {
            return "Glide device"
        }

        let upper = trimmed.uppercased()
        if let exact = exactModelNames[upper] {
            return exact
        }

        for entry in prefixModelNames where upper.hasPrefix(entry.prefix) {
            return entry.friendlyName
        }

        if matches(oppoRegex, trimmed) { return "OPPO (\(upper))" }
        if matches(realmeRegex, trimmed) { return "realme (\(upper))" }
        if matches(samsungRegex, trimmed) { return "Samsung (\(upper))" }
        if matches(xiaomiRegex, trimmed) { return "Xiaomi (\(upper))" }
        if matches(vivoRegex, trimmed) { return "vivo (\(upper))" }
        if matches(motorolaRegex, trimmed) { return "Motorola (\(upper))" }
        if matches(sonyRegex, trimmed) { return "Sony (\(upper))" }

        return trimmed
    }

    private static func matches(_ regex: NSRegularExpression, _ value: String) -> Bool {
        let range = NSRange(value.startIndex..<value.endIndex, in: value)
        return regex.firstMatch(in: value, options: [], range: range) != nil
    }
}
