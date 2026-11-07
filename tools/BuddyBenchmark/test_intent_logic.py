import re

LaunchCommandRegex = re.compile(r"^(open|launch|start|run|go to|oh been|o been|oben|hope on)\s+(.+)$", re.IGNORECASE)
YouTubeContextRegex = re.compile(r"\b(search|find|play|open|launch|go to)\s+(youtube|you\s+tube|u\s+tube|utube|you\s+do|u\s+do)\b", re.IGNORECASE)

test_cases = [
    ("oh been grown", True, "ApplicationLaunch", "open", "grown"),
    ("Open Chrome", True, "ApplicationLaunch", "open", "chrome"),
    ("o been chrome", True, "ApplicationLaunch", "open", "chrome"),
    ("hope on spotify", True, "ApplicationLaunch", "open", "spotify"),
    ("Search You Do", True, "WebSearch", "search", "youtube"),
    ("search you do for gta 6", True, "WebSearch", "search", "youtube for gta 6"),
    ("How has the plant grown?", False, "Conversation", "", ""),
    ("The revenue has grown", False, "Conversation", "", ""),
    ("Please clean the living room", False, "Conversation", "", ""),
    ("I need to pay my bill", False, "Conversation", "", ""),
    ("How do you do?", False, "Conversation", "", "")
]

print("Testing Intent & Regex Logic:")
print("-" * 75)
for text, expect_cmd, expect_type, expect_verb, expect_subj in test_cases:
    # 1. YouTube context replacement
    cleaned = YouTubeContextRegex.sub(r"\1 youtube", text)
    
    # 2. Polite prefix strip
    norm = re.sub(r"^(can you please|please can you|could you please|please could you|can you|could you|please|buddy|hey buddy|zara)\s+", "", cleaned, flags=re.IGNORECASE).strip()
    
    # 3. Intent detection
    cmd_type = "Conversation"
    verb = ""
    subj = ""
    m_launch = LaunchCommandRegex.match(norm)
    if m_launch:
        cmd_type = "ApplicationLaunch"
        verb = "open" if m_launch.group(1).lower() in ("oh been", "o been", "oben", "hope on", "start", "run", "go to") else m_launch.group(1).lower()
        subj = m_launch.group(2).strip()
    elif norm.lower().startswith("search"):
        m_search = re.match(r"^(search|find|lookup|look up)\s+(.+)$", norm, re.IGNORECASE)
        if m_search:
            cmd_type = "WebSearch"
            verb = m_search.group(1).lower()
            subj = m_search.group(2).strip()
    
    is_cmd = (cmd_type != "Conversation")
    status = "PASS" if is_cmd == expect_cmd and cmd_type == expect_type else "FAIL"
    print(f"[{status}] '{text}' -> Intent: {cmd_type}, Verb: '{verb}', Subj: '{subj}'")
