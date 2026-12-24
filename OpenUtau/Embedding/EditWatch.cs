using OpenUtau.Core;

namespace OpenUtau.App.Embedding {
    /// <summary>
    /// Tells a subscriber of <see cref="DocManager"/> which of what it hears is an edit to the project, Undo and Redo
    /// included. Most edits are commands, but <see cref="DocManager.ExecuteDocEdit"/> changes the project without one,
    /// and only the notifications after it show that it did.
    /// </summary>
    sealed class EditWatch {
        long seen = DocManager.Inst.EditId;
        // Commands of the open undo group, which the group's own step in the history follows.
        bool counted;

        /// <summary>Whether the project was edited since the last call. Call it with each command once.</summary>
        public bool Edited(UCommand cmd) {
            long now = DocManager.Inst.EditId;
            bool moved = now != seen;
            seen = now;
            if (cmd is LoadProjectNotification) {
                counted = false;
                return false;
            }
            if (cmd is not UNotification) {
                // Undo and Redo move through the history before they publish the commands of its step.
                counted = !moved;
                return true;
            }
            if (!moved) {
                return false;
            }
            bool command = counted;
            counted = false;
            return !command;
        }
    }
}
