use std::collections::VecDeque;

use crate::SessionEvent;

const MAX_MESSAGES: usize = 256;
const MAX_MESSAGE_BYTES: usize = 8 * 1024 * 1024;

#[derive(Default)]
pub(crate) struct EventQueue {
    pending: VecDeque<SessionEvent>,
    messages: usize,
    message_bytes: usize,
}

impl EventQueue {
    pub(crate) fn push(&mut self, event: SessionEvent) {
        if let SessionEvent::Message(message) = &event {
            if self.messages >= MAX_MESSAGES
                || message.len() > MAX_MESSAGE_BYTES - self.message_bytes
            {
                return;
            }
            self.messages += 1;
            self.message_bytes += message.len();
        }
        // Keep control events and responses to explicit requests in delivery order.
        self.pending.push_back(event);
    }

    pub(crate) fn front(&self) -> Option<&SessionEvent> {
        self.pending.front()
    }

    pub(crate) fn pop(&mut self) {
        if let Some(SessionEvent::Message(message)) = self.pending.pop_front() {
            self.messages -= 1;
            self.message_bytes -= message.len();
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn limits_pending_messages_without_dropping_control_events() {
        let mut queue = EventQueue::default();
        for _ in 0..MAX_MESSAGES {
            queue.push(SessionEvent::Message("queued".into()));
        }
        queue.push(SessionEvent::Message("overflow".into()));
        queue.push(SessionEvent::LoadFinished("control".into()));
        queue.pop();
        queue.push(SessionEvent::Message("accepted".into()));
        for _ in 1..MAX_MESSAGES {
            assert!(matches!(queue.front(), Some(SessionEvent::Message(s)) if s == "queued"));
            queue.pop();
        }
        assert!(matches!(queue.front(), Some(SessionEvent::LoadFinished(s)) if s == "control"));
        queue.pop();
        assert!(matches!(queue.front(), Some(SessionEvent::Message(s)) if s == "accepted"));
    }

    #[test]
    fn recovers_the_byte_budget_when_a_message_is_read() {
        let mut queue = EventQueue::default();
        queue.push(SessionEvent::Message("x".repeat(MAX_MESSAGE_BYTES)));
        queue.push(SessionEvent::Message("overflow".into()));
        queue.pop();
        assert!(queue.front().is_none());
        queue.push(SessionEvent::Message("accepted".into()));
        assert!(matches!(queue.front(), Some(SessionEvent::Message(s)) if s == "accepted"));
    }
}
