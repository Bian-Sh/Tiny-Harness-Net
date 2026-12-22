---
{
  "name": "activity-plan",
  "title": "活动计划",
  "description": "需要制定工作坊或会议议程、准备清单和后续分工时使用。",
  "required_tools": ["ask_user", "make_skill_activity_plan"]
}
---
# 活动计划

按会话已知信息拟定议程。活动形式未确定时，使用 `ask_user` 确认工作坊或会议。收到确认后，用当前轮提供的 `make_skill_activity_plan` 生成清单。

以 Markdown 呈现可执行的安排。区分提前准备、活动环节和结束后的工作，不声称已经预约场地、发出通知或执行其他外部操作。
