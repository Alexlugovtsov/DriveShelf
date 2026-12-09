import Foundation

/// Grants exclusive use of named resources (drives, USB bridges).
/// A job asks for all its keys at once and waits until none of them is held,
/// so drives in one enclosure are read one at a time while separate drives run in parallel.
public actor ResourceLock {
    private var held: Set<String> = []
    private var waiters: [(keys: Set<String>, cont: CheckedContinuation<Void, Never>)] = []

    public init() {}

    public func acquire(_ keys: Set<String>) async {
        if held.isDisjoint(with: keys) && !waiters.contains(where: { !$0.keys.isDisjoint(with: keys) }) {
            held.formUnion(keys)
            return
        }
        await withCheckedContinuation { waiters.append((keys, $0)) }
    }

    public func release(_ keys: Set<String>) {
        held.subtract(keys)
        var i = 0
        while i < waiters.count {
            let w = waiters[i]
            // first come, first served: a waiter may not jump an earlier one that wants the same keys
            let blockedByEarlier = waiters[..<i].contains { !$0.keys.isDisjoint(with: w.keys) }
            if held.isDisjoint(with: w.keys) && !blockedByEarlier {
                held.formUnion(w.keys)
                waiters.remove(at: i)
                w.cont.resume()
            } else {
                i += 1
            }
        }
    }

    public var heldKeys: Set<String> { held }

    /// Keys a job on these volumes should lock: the enclosure when known, else the drive itself.
    public static func keys(for volumes: [VolumeInfo]) -> Set<String> {
        Set(volumes.map { $0.enclosureID ?? "drive:\($0.id)" })
    }
}
