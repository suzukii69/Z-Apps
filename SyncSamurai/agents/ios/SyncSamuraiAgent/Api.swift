import CryptoKit
import Foundation

struct ServerError: LocalizedError {
    let message: String
    var status: Int = 0
    var errorDescription: String? { message }
}

/// The SyncSamurai device-backup protocol (see SyncSamurai.Protocol/Api.cs on the PC).
/// The PC's certificate is self-signed; it is trusted only if its SHA-256 matches `pinned`.
/// With `pinned == nil` (the pairing handshake only) any certificate is accepted and its fingerprint is recorded in `seenFingerprint`.
final class Api: NSObject, URLSessionDelegate {
    static let defaultPort = 47321
    static let chunk = 4 * 1024 * 1024
    static var version: String { Bundle.main.infoDictionary?["CFBundleShortVersionString"] as? String ?? "1.0" }

    let base: String
    private let pinned: String?
    private let token: String?
    private(set) var seenFingerprint: String?
    private lazy var session: URLSession = {
        let cfg = URLSessionConfiguration.ephemeral
        cfg.timeoutIntervalForRequest = 120
        cfg.waitsForConnectivity = false
        return URLSession(configuration: cfg, delegate: self, delegateQueue: nil)
    }()

    init(server: String, pinned: String?, token: String? = nil) {
        base = "https://" + Api.normalize(server)
        self.pinned = pinned
        self.token = token
    }

    deinit { session.finishTasksAndInvalidate() }

    // MARK: certificate pinning

    func urlSession(_ session: URLSession, didReceive challenge: URLAuthenticationChallenge,
                    completionHandler: @escaping (URLSession.AuthChallengeDisposition, URLCredential?) -> Void) {
        guard challenge.protectionSpace.authenticationMethod == NSURLAuthenticationMethodServerTrust,
              let trust = challenge.protectionSpace.serverTrust,
              let chain = SecTrustCopyCertificateChain(trust) as? [SecCertificate],
              let leaf = chain.first else {
            completionHandler(.cancelAuthenticationChallenge, nil)
            return
        }
        // The certificate itself is pinned, so the host name it was issued for doesn't matter (PCs change IPs).
        let fp = Api.fingerprint(SecCertificateCopyData(leaf) as Data)
        seenFingerprint = fp
        if let pinned, fp.caseInsensitiveCompare(pinned) != .orderedSame {
            completionHandler(.cancelAuthenticationChallenge, nil)
            return
        }
        completionHandler(.useCredential, URLCredential(trust: trust))
    }

    // MARK: plumbing

    private func request(_ path: String, _ method: String) -> URLRequest {
        var r = URLRequest(url: URL(string: base + path)!)
        r.httpMethod = method
        r.timeoutInterval = 120
        r.setValue("SyncSamurai-Agent-iOS/\(Api.version)", forHTTPHeaderField: "User-Agent")
        if let token { r.setValue("Bearer \(token)", forHTTPHeaderField: "Authorization") }
        return r
    }

    private func send(_ r: URLRequest) async throws -> Data {
        let data: Data, response: URLResponse
        do {
            (data, response) = try await session.data(for: r)
        } catch let e as URLError where e.code == .cancelled || e.code == .serverCertificateUntrusted || e.code == .secureConnectionFailed {
            if pinned != nil, seenFingerprint != nil, seenFingerprint?.caseInsensitiveCompare(pinned!) != .orderedSame {
                throw ServerError(message: "The PC's certificate doesn't match the one this device paired with. If SyncSamurai was reinstalled on the PC, pair again.")
            }
            throw ServerError(message: "Can't reach the SyncSamurai PC: \(e.localizedDescription)")
        } catch {
            throw ServerError(message: "Can't reach the SyncSamurai PC: \(error.localizedDescription)")
        }
        let code = (response as? HTTPURLResponse)?.statusCode ?? 0
        if (200..<300).contains(code) { return data }
        let msg = (try? JSONSerialization.jsonObject(with: data) as? [String: Any])?["error"] as? String ?? "HTTP \(code)"
        throw ServerError(message: msg, status: code)
    }

    private func call<T: Decodable>(_ path: String, _ method: String, _ body: [String: Any]? = nil, as: T.Type) async throws -> T {
        var r = request(path, method)
        if let body {
            r.setValue("application/json", forHTTPHeaderField: "Content-Type")
            r.httpBody = try JSONSerialization.data(withJSONObject: body)
        }
        let data = try await send(r)
        do { return try JSONDecoder().decode(T.self, from: data) }
        catch { throw ServerError(message: "The PC sent an answer this app doesn't understand.") }
    }

    // MARK: endpoints

    struct Info: Decodable { let product: String; let protocolVersion: Int; let serverName: String; let fingerprint: String; let pairingOpen: Bool }
    struct Paired: Decodable { let deviceId: String; let token: String; let serverName: String }
    struct Manifest: Decodable { let sessionId: String; let needed: [String] }
    struct UploadState: Decodable { let uploadId: String; let offset: Int64; let done: Bool }
    struct Finished: Decodable { let stored: Int; let recycled: Int; let warning: String? }
    struct RemoteFile: Decodable { let path: String; let size: Int64; let mtimeUnixMs: Int64; let sha256: String }
    struct Empty: Decodable {}

    func info() async throws -> Info { try await call("/api/info", "GET", as: Info.self) }

    func pair(code: String, deviceName: String) async throws -> Paired {
        try await call("/api/pair", "POST", ["code": code, "deviceName": deviceName, "platform": "iOS", "agentVersion": Api.version], as: Paired.self)
    }

    func hello(resources: [String]) async throws {
        _ = try await send(jsonRequest("/api/v1/hello", ["agentVersion": Api.version, "platform": "iOS", "resources": resources]))
    }

    func manifest(resource: String, files: [LocalFile], complete: Bool) async throws -> Manifest {
        let list = files.map { ["path": $0.path, "size": $0.size, "mtimeUnixMs": $0.mtimeMs] as [String: Any] }
        return try await call("/api/v1/manifest", "POST", ["resource": resource, "files": list, "complete": complete], as: Manifest.self)
    }

    func startUpload(session: String, resource: String, file: LocalFile, size: Int64, sha256: String) async throws -> UploadState {
        try await call("/api/v1/upload", "POST", ["sessionId": session, "resource": resource, "path": file.path, "size": size,
                                                  "mtimeUnixMs": file.mtimeMs, "sha256": sha256], as: UploadState.self)
    }

    func sendChunk(id: String, offset: Int64, data: Data) async throws -> UploadState {
        var r = request("/api/v1/upload/\(id)?offset=\(offset)", "PUT")
        r.setValue("application/octet-stream", forHTTPHeaderField: "Content-Type")
        r.httpBody = data
        let body = try await send(r)
        do { return try JSONDecoder().decode(UploadState.self, from: body) }
        catch { throw ServerError(message: "The PC sent an answer this app doesn't understand.") }
    }

    func finish(session: String, mirrorDeletes: Bool, errors: Int) async throws -> Finished {
        try await call("/api/v1/finish", "POST", ["sessionId": session, "mirrorDeletes": mirrorDeletes, "errors": errors], as: Finished.self)
    }

    func resources() async throws -> [String] { try await call("/api/v1/resources", "GET", as: [String].self) }

    func files(resource: String) async throws -> [RemoteFile] {
        try await call("/api/v1/files?resource=\(Api.enc(resource))", "GET", as: [RemoteFile].self)
    }

    /// Downloads one file to `to` (a temporary file the caller moves into place).
    func download(resource: String, path: String, to: URL) async throws {
        let r = request("/api/v1/file?resource=\(Api.enc(resource))&path=\(Api.enc(path))", "GET")
        let (tmp, response): (URL, URLResponse)
        do { (tmp, response) = try await session.download(for: r) }
        catch { throw ServerError(message: "Can't reach the SyncSamurai PC: \(error.localizedDescription)") }
        let code = (response as? HTTPURLResponse)?.statusCode ?? 0
        guard code == 200 else { throw ServerError(message: "HTTP \(code)", status: code) }
        try? FileManager.default.removeItem(at: to)
        try FileManager.default.moveItem(at: tmp, to: to)
    }

    private func jsonRequest(_ path: String, _ body: [String: Any]) throws -> URLRequest {
        var r = request(path, "POST")
        r.setValue("application/json", forHTTPHeaderField: "Content-Type")
        r.httpBody = try JSONSerialization.data(withJSONObject: body)
        return r
    }

    // MARK: helpers shared with the PC rules

    static func normalize(_ server: String) -> String {
        var s = server.trimmingCharacters(in: .whitespaces)
        if s.lowercased().hasPrefix("https://") { s = String(s.dropFirst(8)) }
        while s.hasSuffix("/") { s.removeLast() }
        // IPv6 literals look like [fe80::1]:47321; anything else has a ':' only before a port.
        let hasPort = s.hasPrefix("[") ? s.contains("]:") : s.contains(":")
        if !hasPort { s += ":\(defaultPort)" }
        return s
    }

    static func fingerprint(_ der: Data) -> String {
        SHA256.hash(data: der).map { String(format: "%02X", $0) }.joined(separator: ":")
    }

    static func short(_ fp: String) -> String { fp.split(separator: ":").prefix(8).joined(separator: ":") }

    /// Same rule as the PC: forward slashes, no "..", nothing absolute.
    static func safePath(_ p: String) -> Bool {
        if p.isEmpty || p.count > 4096 || p.hasPrefix("/") || p.contains("\\") || p.contains("\0") { return false }
        return !p.split(separator: "/", omittingEmptySubsequences: false).contains { $0.isEmpty || $0 == "." || $0 == ".." }
    }

    static func sha256(file: URL) throws -> String {
        let h = try FileHandle(forReadingFrom: file)
        defer { try? h.close() }
        var hasher = SHA256()
        while let d = try h.read(upToCount: 1 << 16), !d.isEmpty { hasher.update(data: d) }
        return hasher.finalize().map { String(format: "%02X", $0) }.joined()
    }

    static func enc(_ s: String) -> String {
        var allowed = CharacterSet.alphanumerics
        allowed.insert(charactersIn: "-._~")
        return s.addingPercentEncoding(withAllowedCharacters: allowed) ?? s
    }
}
